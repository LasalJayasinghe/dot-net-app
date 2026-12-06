using dotnetApp.Application.Dtos;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Application.Services.Assets;

/// <summary>One market in the dashboard's "market pulse" strip.</summary>
public class PulseItemDto
{
    public string AssetClass { get; set; } = null!;   // registry key of the class that put it there
    public string Symbol { get; set; } = null!;       // "ASPI", "BTCUSDT", "XAU", "XAG", "USDLKR", "EURLKR"
    public string Label { get; set; } = null!;        // "ASPI · Colombo Stock Exchange"
    public decimal Price { get; set; }
    public decimal ChangePercent { get; set; }
    public string Unit { get; set; } = null!;         // "pts", "USDT", "USD / oz", "LKR"
    public bool IsLive { get; set; }                  // market open / feed live
}

/// <summary>A holding's move today, from any portfolio, valued in LKR for ranking.</summary>
public class HoldingMoverDto
{
    public int PortfolioId { get; set; }
    public string PortfolioName { get; set; } = null!;
    public string AssetClass { get; set; } = null!;
    public string Symbol { get; set; } = null!;
    public string? Name { get; set; }
    public string Currency { get; set; } = null!;     // the portfolio's base currency
    public decimal Price { get; set; }
    public decimal DayChangePercent { get; set; }
    public decimal ValueLkr { get; set; }
    public decimal DayProfitLossLkr { get; set; }
}

public class DashboardOverviewDto
{
    public NetWorthOverviewDto NetWorth { get; set; } = new();
    /// <summary>Only the markets of the asset classes the user has a portfolio in.</summary>
    public List<PulseItemDto> Pulse { get; set; } = new();
    /// <summary>Biggest movers today across every portfolio (by |day change %|).</summary>
    public List<HoldingMoverDto> Movers { get; set; } = new();
    /// <summary>CSE codes held in any stocks portfolio (for "upcoming dividends" and news filtering).</summary>
    public List<string> HeldStockSymbols { get; set; } = new();
    public int HoldingCount { get; set; }
    public int AssetClassCount { get; set; }
    public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Builds the asset-agnostic dashboard in one request: net worth (incl. cash) with the allocation by
/// asset class, the market pulse for the classes held, and the day's movers across all holdings.
/// Everything is priced once through <see cref="PortfolioService.GetBookAsync"/>.
/// </summary>
public class DashboardService
{
    private const int MoverCount = 8;

    private readonly PortfolioService _portfolios;
    private readonly AppDbContext _db;
    private readonly BinanceService _binance;
    private readonly GlobalMarketStore _global;

    public DashboardService(PortfolioService portfolios, AppDbContext db, BinanceService binance, GlobalMarketStore global)
    {
        _portfolios = portfolios;
        _db = db;
        _binance = binance;
        _global = global;
    }

    public async Task<DashboardOverviewDto> GetOverviewAsync(string userId, CancellationToken ct = default)
    {
        var book = await _portfolios.GetBookAsync(userId, includeHoldings: true, ct);
        var classes = book.NetWorth.Portfolios
            .Select(p => Enum.Parse<PortfolioType>(p.Type))
            .Distinct()
            .OrderBy(t => t)
            .ToList();

        var movers = book.Holdings
            .Where(x => x.Holding.CurrentPrice > 0 && x.Holding.DayChangePercent != 0)
            .OrderByDescending(x => Math.Abs(x.Holding.DayChangePercent))
            .Take(MoverCount)
            .Select(x => new HoldingMoverDto
            {
                PortfolioId = x.Portfolio.Id,
                PortfolioName = x.Portfolio.Name,
                AssetClass = x.Portfolio.AssetClass,
                Symbol = x.Holding.Symbol,
                Name = x.Holding.Name,
                Currency = x.Portfolio.BaseCurrency,
                Price = x.Holding.CurrentPrice,
                DayChangePercent = x.Holding.DayChangePercent,
                ValueLkr = Math.Round(x.Holding.CurrentValue * x.Portfolio.RateToLkr, 2),
                DayProfitLossLkr = Math.Round(x.Holding.DayProfitLoss * x.Portfolio.RateToLkr, 2),
            })
            .ToList();

        var heldCurrencies = book.Holdings
            .Where(x => x.Portfolio.AssetClass == "forex")
            .Select(x => x.Holding.Symbol.ToUpperInvariant())
            .Distinct()
            .ToList();

        return new DashboardOverviewDto
        {
            NetWorth = book.NetWorth,
            Pulse = await BuildPulseAsync(classes, heldCurrencies, book.Rates, ct),
            Movers = movers,
            HeldStockSymbols = book.Holdings
                .Where(x => x.Portfolio.AssetClass == "stocks")
                .Select(x => CseSymbols.ToLookup(x.Holding.Symbol))
                .Distinct()
                .ToList(),
            HoldingCount = book.Holdings.Count,
            AssetClassCount = classes.Count,
        };
    }

    private async Task<List<PulseItemDto>> BuildPulseAsync(
        List<PortfolioType> classes, List<string> heldCurrencies, FxRates fx, CancellationToken ct)
    {
        var pulse = new List<PulseItemDto>();
        foreach (var type in classes)
        {
            var info = AssetClassRegistry.For(type);
            switch (type)
            {
                case PortfolioType.Stocks:
                {
                    var aspi = await _db.MarketIndices.AsNoTracking()
                        .Where(i => i.IndexType == MarketIndexType.ASPI)
                        .OrderByDescending(i => i.UpdatedAt)
                        .FirstOrDefaultAsync(ct);
                    if (aspi != null)
                        pulse.Add(new PulseItemDto
                        {
                            AssetClass = info.Key, Symbol = "ASPI", Label = info.PulseLabel, Unit = "pts",
                            Price = aspi.Value, ChangePercent = aspi.Percentage,
                            IsLive = DateTime.UtcNow - aspi.UpdatedAt < TimeSpan.FromMinutes(15),
                        });
                    break;
                }
                case PortfolioType.Crypto:
                {
                    var btc = _binance.GetTicker("BTCUSDT");
                    if (btc != null)
                        pulse.Add(new PulseItemDto
                        {
                            AssetClass = info.Key, Symbol = "BTCUSDT", Label = info.PulseLabel, Unit = "USDT",
                            Price = btc.LastPrice, ChangePercent = btc.PriceChangePercent, IsLive = true,
                        });
                    break;
                }
                case PortfolioType.Metals:
                    foreach (var inst in info.Instruments)
                    {
                        if (inst.QuoteSymbol is not { } qs || _global.Quote(qs) is not { Price: > 0 } q) continue;
                        pulse.Add(new PulseItemDto
                        {
                            AssetClass = info.Key, Symbol = inst.Symbol, Label = $"{inst.Symbol} / USD · {inst.Name}",
                            Unit = "USD / oz", Price = q.Price, ChangePercent = q.ChangePercent, IsLive = q.IsOpen,
                        });
                    }
                    break;
                case PortfolioType.Forex:
                {
                    // USD/LKR always, plus up to three other currencies the user holds.
                    var codes = new[] { "USD" }.Concat(heldCurrencies.Where(c => c != "USD" && c != "LKR")).Take(4);
                    foreach (var code in codes)
                    {
                        var now = fx.Rate(code, "LKR");
                        var prev = fx.PreviousRate(code, "LKR");
                        if (now <= 0) continue;
                        pulse.Add(new PulseItemDto
                        {
                            AssetClass = info.Key, Symbol = $"{code}LKR", Label = $"{code} / LKR · Forex", Unit = "LKR",
                            Price = Math.Round(now, 4),
                            ChangePercent = prev > 0 ? Math.Round((now - prev) / prev * 100, 2) : 0,
                            IsLive = _global.Quote("LKR=X")?.IsOpen ?? false,
                        });
                    }
                    break;
                }
            }
        }
        return pulse;
    }
}
