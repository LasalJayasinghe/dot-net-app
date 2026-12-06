using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Application.Services.Assets;

/// <summary>
/// A point-in-time set of exchange rates able to convert between LKR, USDT, USD and every currency in
/// <see cref="AssetClassRegistry.Currencies"/>. Everything is expressed as "LKR per unit":
///   LKR  → 1
///   USDT → the Binance P2P rate (CurrencyExchangeRates, what the app has always used), else official USD/LKR
///   USD  → official USD/LKR (Yahoo "LKR=X"), else the P2P USDT rate
///   other→ USD/LKR ÷ (units per USD, Yahoo "{CCY}=X")
/// LKR → USDT keeps using the stored LKR→USDT P2P rate when there is one, so existing net-worth numbers
/// don't move.
/// </summary>
public sealed class FxRates
{
    private readonly Dictionary<string, (decimal Now, decimal Previous)> _lkrPer;
    private readonly decimal _lkrToUsdt;

    public FxRates(Dictionary<string, (decimal Now, decimal Previous)> lkrPer, decimal usdtToLkr, decimal lkrToUsdt)
    {
        _lkrPer = new(lkrPer, StringComparer.OrdinalIgnoreCase);
        UsdtToLkr = usdtToLkr;
        _lkrToUsdt = lkrToUsdt > 0 ? lkrToUsdt : usdtToLkr > 0 ? 1m / usdtToLkr : 0m;
    }

    /// <summary>The P2P USDT → LKR rate (0 when none is stored yet).</summary>
    public decimal UsdtToLkr { get; }

    public decimal LkrToUsdt => _lkrToUsdt;

    /// <summary>Official USD → LKR (falls back to the P2P USDT rate).</summary>
    public decimal UsdToLkr => _lkrPer.GetValueOrDefault("USD").Now;

    /// <summary>True when the currency can be converted.</summary>
    public bool Knows(string currency) => _lkrPer.TryGetValue(currency, out var r) && r.Now > 0;

    /// <summary>Units of <paramref name="to"/> per unit of <paramref name="from"/>; 0 when either side is unknown.</summary>
    public decimal Rate(string from, string to) => RateCore(from, to, previous: false);

    /// <summary>Same as <see cref="Rate"/> at the previous close (for day change); P2P has no history, so USDT uses today's.</summary>
    public decimal PreviousRate(string from, string to) => RateCore(from, to, previous: true);

    private decimal RateCore(string from, string to, bool previous)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return 1m;
        if (from.Equals("LKR", StringComparison.OrdinalIgnoreCase) &&
            to.Equals("USDT", StringComparison.OrdinalIgnoreCase) && _lkrToUsdt > 0)
            return _lkrToUsdt;

        if (!_lkrPer.TryGetValue(from, out var f) || !_lkrPer.TryGetValue(to, out var t)) return 0m;
        var fv = previous && f.Previous > 0 ? f.Previous : f.Now;
        var tv = previous && t.Previous > 0 ? t.Previous : t.Now;
        return fv > 0 && tv > 0 ? fv / tv : 0m;
    }
}

/// <summary>Builds <see cref="FxRates"/> from the global-markets quote store and the stored P2P USDT rate.</summary>
public class FxRateService
{
    private readonly AppDbContext _db;
    private readonly GlobalMarketStore _store;
    private readonly GlobalMarketService _globalMarkets;
    private readonly ILogger<FxRateService> _logger;

    public FxRateService(AppDbContext db, GlobalMarketStore store, GlobalMarketService globalMarkets, ILogger<FxRateService> logger)
    {
        _db = db;
        _store = store;
        _globalMarkets = globalMarkets;
        _logger = logger;
    }

    /// <param name="needFeed">
    /// True when the caller values metals / forex: if the feed hasn't loaded yet (first seconds after a
    /// restart) it is fetched now instead of valuing those holdings at zero.
    /// </param>
    public async Task<FxRates> GetRatesAsync(bool needFeed = false, CancellationToken ct = default)
    {
        if (needFeed && _store.Snapshot == null)
        {
            try { await _globalMarkets.GetOverviewAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Global market feed unavailable; FX / metals will be valued from what is cached");
            }
        }

        var p2p = await _db.CurrencyExchangeRates.AsNoTracking()
            .Where(r => (r.FromCurrency == "USDT" && r.ToCurrency == "LKR") || (r.FromCurrency == "LKR" && r.ToCurrency == "USDT"))
            .Select(r => new { r.FromCurrency, r.Rate })
            .ToListAsync(ct);
        var usdtToLkr = p2p.FirstOrDefault(r => r.FromCurrency == "USDT")?.Rate ?? 0m;
        var lkrToUsdt = p2p.FirstOrDefault(r => r.FromCurrency == "LKR")?.Rate ?? 0m;

        return Build(_store.Quotes, usdtToLkr, lkrToUsdt);
    }

    public static FxRates Build(
        IReadOnlyDictionary<string, DTOs.GlobalMarketQuoteDto> quotes, decimal usdtToLkr, decimal lkrToUsdt)
    {
        var lkrPer = new Dictionary<string, (decimal Now, decimal Previous)>(StringComparer.OrdinalIgnoreCase)
        {
            ["LKR"] = (1m, 1m),
        };

        // Official USD/LKR, falling back to the P2P USDT rate (≈ USD) when Yahoo hasn't answered.
        var usdLkr = quotes.GetValueOrDefault("LKR=X");
        (decimal Now, decimal Previous) usd = usdLkr is { Price: > 0 }
            ? (usdLkr.Price, usdLkr.PreviousClose > 0 ? usdLkr.PreviousClose : usdLkr.Price)
            : (usdtToLkr, usdtToLkr);
        if (usd.Now > 0) lkrPer["USD"] = usd;

        var usdtNow = usdtToLkr > 0 ? usdtToLkr : usd.Now;
        if (usdtNow > 0) lkrPer["USDT"] = (usdtNow, usdtNow);

        if (usd.Now > 0)
        {
            foreach (var (code, _) in AssetClassRegistry.Currencies)
            {
                if (code == "USD") continue;
                if (quotes.GetValueOrDefault($"{code}=X") is not { Price: > 0 } q) continue;
                var prevPerUsd = q.PreviousClose > 0 ? q.PreviousClose : q.Price;
                lkrPer[code] = (usd.Now / q.Price, usd.Previous / prevPerUsd);
            }
        }

        return new FxRates(lkrPer, usdtToLkr, lkrToUsdt);
    }
}
