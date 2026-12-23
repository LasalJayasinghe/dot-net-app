using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Market;
using dotnetApp.Application.Trading.Strategies;
using dotnetApp.Domain.Common;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace dotnetApp.Application.Trading.Backtest;

/// <summary>A strategy that can be backtested, and how to make a fresh copy of it.</summary>
public sealed record BacktestStrategyInfo(
    string Id, string Name, string Description, string Market, string Timeframe, bool IsLive,
    Func<string?, ITradingStrategy> Create);

public sealed class BacktestRequest
{
    public string StrategyId { get; set; } = "";
    /// <summary>CSE strategies only: the stock, e.g. JKH or JKH.N0000.</summary>
    public string? Symbol { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    /// <summary>Defaults: 1,000 USDT (crypto) or LKR 1,000,000 (CSE).</summary>
    public decimal? InitialBalance { get; set; }
}

public sealed class BacktestException(string message) : Exception(message);

/// <summary>
/// Runs a strategy over past prices: Binance candles (fetched from the public REST API and cached)
/// for crypto, the stored <c>CsePriceDaily</c> history for CSE stocks. Uses the same strategy classes
/// and paper account as the live bots.
/// </summary>
public class BacktestService
{
    /// <summary>Most candles one run may load across all its feeds (keeps Binance calls and memory bounded).</summary>
    public const int MaxCandles = 150_000;

    /// <summary>Binance spot data starts here.</summary>
    private static readonly DateTime BinanceStart = new(2017, 8, 17, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Slippage added to the Binance fee per side, as in the strategy research.</summary>
    public const decimal CryptoSlippage = 0.0005m;

    private static readonly TimeSpan CandleCacheTtl = TimeSpan.FromHours(6);

    /// <summary>One run at a time: a long run fetches thousands of candles.</summary>
    private static readonly SemaphoreSlim RunLock = new(1, 1);

    private readonly BinanceMarketClient _binance;
    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly decimal _cryptoFee;

    public BacktestService(IHttpClientFactory http, AppDbContext db, IMemoryCache cache, TradingEngine engine,
        ILogger<BacktestService> logger)
    {
        _binance = new BinanceMarketClient(http, logger);
        _db = db;
        _cache = cache;
        _cryptoFee = engine.FeeRate;
    }

    /// <summary>
    /// Strategies that use candles only (order-book, trade-flow and funding strategies can't be replayed
    /// from klines; the adaptive grid picks its coins live from Binance volume).
    /// </summary>
    public static readonly IReadOnlyList<BacktestStrategyInfo> Catalog = BuildCatalog();

    private static List<BacktestStrategyInfo> BuildCatalog()
    {
        var list = new List<BacktestStrategyInfo>();

        void Crypto(Func<ITradingStrategy> make, bool live)
        {
            var sample = make();
            list.Add(new BacktestStrategyInfo(sample.Id, sample.Name, sample.Description, "crypto", sample.Timeframe, live,
                _ => make()));
        }

        Crypto(() => new TrendRotationStrategy(TrendRotationSettings.Balanced), true);
        Crypto(() => new TrendRotationStrategy(TrendRotationSettings.Calm), true);
        Crypto(() => new EmaTrendCrossStrategy(), true);
        Crypto(() => new DcaStrategy(), true);
        Crypto(() => new GridStrategy(), true);
        Crypto(() => new VolatilitySwingStrategy(), false);
        Crypto(() => new EmaCrossStrategy(), false);
        Crypto(() => new MacdStrategy(), false);
        Crypto(() => new DonchianBreakoutStrategy(), false);
        Crypto(() => new SupertrendStrategy(), false);
        Crypto(() => new BollingerReversionStrategy(), false);
        Crypto(() => new RsiReversionStrategy(), false);
        Crypto(() => new VwapReversionStrategy(), false);
        Crypto(() => new BollingerSqueezeStrategy(), false);
        Crypto(() => new MomentumRotationStrategy(), false);
        Crypto(() => new EthBtcPairsStrategy(), false);

        var smaSample = new CseSmaTrendStrategy("X");
        list.Add(new BacktestStrategyInfo(smaSample.Id, smaSample.Name, smaSample.Description, "cse", "1d", false,
            s => new CseSmaTrendStrategy(s!)));
        var rsiSample = new CseRsiReversionStrategy("X");
        list.Add(new BacktestStrategyInfo(rsiSample.Id, rsiSample.Name, rsiSample.Description, "cse", "1d", false,
            s => new CseRsiReversionStrategy(s!)));
        return list;
    }

    /// <summary>How many candles a run needs, warm-up included.</summary>
    public static long CandlesNeeded(StrategyFeeds feeds, DateTime from, DateTime to) =>
        feeds.Candles.Sum(f => (long)Math.Ceiling((to - from) / f.Duration) + feeds.WarmupCandles);

    public async Task<BacktestResult> RunAsync(BacktestRequest request, CancellationToken ct)
    {
        var info = Catalog.FirstOrDefault(s => s.Id == request.StrategyId)
                   ?? throw new BacktestException($"Unknown strategy '{request.StrategyId}'.");

        if (request.To <= request.From) throw new BacktestException("The end date must be after the start date.");
        if (request.To > DateOnly.FromDateTime(DateTime.UtcNow)) throw new BacktestException("The end date can't be in the future.");

        if (!await RunLock.WaitAsync(TimeSpan.FromSeconds(1), ct))
            throw new BacktestException("Another backtest is running. Try again in a moment.");
        try
        {
            return info.Market == "cse"
                ? await RunCseAsync(info, request, ct)
                : await RunCryptoAsync(info, request, ct);
        }
        finally
        {
            RunLock.Release();
        }
    }

    // ── Crypto (Binance) ─────────────────────────────────────────────────────

    private async Task<BacktestResult> RunCryptoAsync(BacktestStrategyInfo info, BacktestRequest request, CancellationToken ct)
    {
        var from = DateTime.SpecifyKind(request.From.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var to = DateTime.SpecifyKind(request.To.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc).AddDays(1);
        if (from < BinanceStart) throw new BacktestException("Binance history starts on 17 Aug 2017.");

        var strategy = info.Create(null);
        var needed = CandlesNeeded(strategy.Feeds, from, to);
        if (needed > MaxCandles)
            throw new BacktestException(
                $"That range needs {needed:N0} candles on the {strategy.Timeframe} timeframe; the limit is {MaxCandles:N0}. Pick a shorter range.");

        var candles = new Dictionary<CandleFeed, IReadOnlyList<Candle>>();
        foreach (var feed in strategy.Feeds.Candles)
        {
            var warmFrom = from - feed.Duration * strategy.Feeds.WarmupCandles;
            if (warmFrom < BinanceStart) warmFrom = BinanceStart;
            candles[feed] = await GetBinanceCandlesAsync(feed, warmFrom, to, ct);
        }

        // Rotation strategies benchmark against BTC, single-coin ones against their own coin.
        var primary = strategy.Feeds.Candles[0].Symbol;
        var benchmark = strategy.Feeds.Candles.Any(f => f.Symbol == "BTCUSDT") ? "BTCUSDT" : primary;

        return BacktestEngine.Run(new BacktestInput
        {
            Strategy = strategy,
            Candles = candles,
            From = from,
            To = to,
            InitialBalance = request.InitialBalance ?? 1000m,
            CostPerSide = _cryptoFee + CryptoSlippage,
            BenchmarkSymbol = benchmark,
        });
    }

    private async Task<IReadOnlyList<Candle>> GetBinanceCandlesAsync(CandleFeed feed, DateTime from, DateTime to, CancellationToken ct)
    {
        var key = $"bt:{feed.Symbol}:{feed.Interval}:{from:yyyyMMddHH}:{to:yyyyMMdd}";
        if (_cache.TryGetValue(key, out IReadOnlyList<Candle>? cached) && cached != null) return cached;

        var all = new List<Candle>();
        var cursor = from;
        while (cursor < to)
        {
            var page = await _binance.GetClosedCandlesAsync(feed, 1000, cursor, to, ct);
            if (page.Count == 0) break;
            all.AddRange(page);
            var next = page[^1].OpenTime + feed.Duration;
            if (next <= cursor) break;
            cursor = next;
        }

        _cache.Set(key, (IReadOnlyList<Candle>)all, CandleCacheTtl);
        return all;
    }

    // ── CSE (stored daily history) ───────────────────────────────────────────

    private async Task<BacktestResult> RunCseAsync(BacktestStrategyInfo info, BacktestRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Symbol)) throw new BacktestException("Pick a CSE stock.");
        var symbol = CseSymbols.ToLookup(request.Symbol);

        var strategy = info.Create(symbol);
        var warmupDays = (int)Math.Ceiling(strategy.Feeds.WarmupCandles * 1.6) + 10; // trading days → calendar days
        var loadFrom = request.From.AddDays(-warmupDays);

        var rows = await _db.CsePriceDaily.AsNoTracking()
            .Where(p => p.Symbol == symbol && p.TradeDate >= loadFrom && p.TradeDate <= request.To && p.Close > 0)
            .OrderBy(p => p.TradeDate)
            .ToListAsync(ct);
        if (rows.Count(r => r.TradeDate >= request.From) < 20)
            throw new BacktestException($"Not enough stored price history for {CseSymbols.BaseOf(symbol)} in that range.");

        var candles = rows.Select(r => ToCandle(symbol, r)).ToList();
        var feed = strategy.Feeds.Candles[0];

        return BacktestEngine.Run(new BacktestInput
        {
            Strategy = strategy,
            Candles = new Dictionary<CandleFeed, IReadOnlyList<Candle>> { [feed] = candles },
            From = CloseUtc(request.From) - TimeSpan.FromSeconds(1),
            To = CloseUtc(request.To),
            InitialBalance = request.InitialBalance ?? 1_000_000m,
            CostPerSide = CseFees.BuyRate,
            BenchmarkSymbol = symbol,
        });
    }

    /// <summary>The CSE close (14:30 Colombo) of a trading day, in UTC.</summary>
    private static DateTime CloseUtc(DateOnly day) =>
        DateTime.SpecifyKind(day.ToDateTime(CseSession.Close) - ColomboTime.Offset, DateTimeKind.Utc);

    public static Candle ToCandle(string symbol, Domain.Entities.CsePriceDaily r)
    {
        var open = r.Open ?? r.PreviousClose ?? r.Close;
        return new Candle
        {
            Symbol = symbol,
            OpenTime = DateTime.SpecifyKind(r.TradeDate.ToDateTime(CseSession.Open) - ColomboTime.Offset, DateTimeKind.Utc),
            CloseTime = CloseUtc(r.TradeDate),
            Open = open,
            High = Math.Max(r.High, Math.Max(open, r.Close)),
            Low = r.Low > 0 ? Math.Min(r.Low, Math.Min(open, r.Close)) : Math.Min(open, r.Close),
            Close = r.Close,
            Volume = r.ShareVolume,
            QuoteVolume = r.Turnover ?? 0,
        };
    }
}
