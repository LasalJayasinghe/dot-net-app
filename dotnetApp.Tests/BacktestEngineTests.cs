using dotnetApp.Application.Trading.Backtest;
using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Market;

namespace dotnetApp.Tests;

/// <summary>The backtest replay: warm-up, fills and the buy-and-hold comparison.</summary>
public class BacktestEngineTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<Candle> Daily(string symbol, params decimal[] closes) =>
        closes.Select((c, i) => new Candle
        {
            Symbol = symbol,
            OpenTime = Start.AddDays(i),
            CloseTime = Start.AddDays(i + 1).AddMilliseconds(-1),
            Open = c, High = c, Low = c, Close = c, Volume = 1,
        }).ToList();

    /// <summary>Buys everything on its first live candle and never sells.</summary>
    private sealed class BuyAndHold : TradingStrategyBase
    {
        public override string Id => "hold";
        public override string Name => "Hold";
        public override string Description => "";
        public override string Category => "";
        public override string Pair => "TEST";
        public override string Timeframe => "1d";
        public override StrategyFeeds Feeds { get; } = new() { Candles = [new("TEST", "1d")] };

        public override void OnCandle(Candle c, string interval, StrategyContext ctx)
        {
            if (ctx.IsLive && ctx.IsFlat && ctx.Cash > 10) ctx.BuyAll("TEST", c.Close, "hold");
        }
    }

    private static BacktestResult Run(ITradingStrategy strategy, List<Candle> candles, int warmupDays, decimal cost = 0.001m) =>
        BacktestEngine.Run(new BacktestInput
        {
            Strategy = strategy,
            Candles = new Dictionary<CandleFeed, IReadOnlyList<Candle>> { [strategy.Feeds.Candles[0]] = candles },
            From = Start.AddDays(warmupDays),
            To = Start.AddDays(candles.Count + 1),
            InitialBalance = 1000m,
            CostPerSide = cost,
            BenchmarkSymbol = candles[0].Symbol,
        });

    [Fact]
    public void Holding_from_the_first_live_candle_matches_buy_and_hold()
    {
        var r = Run(new BuyAndHold(), Daily("TEST", 100, 100, 110, 120, 90, 150), warmupDays: 2);

        Assert.Equal(1, r.Buys);
        Assert.Equal(0, r.Sells);
        // Same entry, same costs: within the quantity rounding of the paper account.
        Assert.InRange(r.FinalEquity - r.BenchmarkFinal, -0.05m, 0.05m);
        Assert.InRange(r.VsBenchmarkPercent, -0.01m, 0.01m);
        Assert.Equal(100m, r.ExposurePercent);
    }

    [Fact]
    public void No_trades_happen_during_warm_up()
    {
        var r = Run(new BuyAndHold(), Daily("TEST", 100, 50, 25, 200), warmupDays: 2);

        // Bought at 25 on the first live candle, not at 100 during warm-up.
        Assert.Single(r.Trades);
        Assert.Equal(25m, r.Trades[0].Price);
    }

    [Fact]
    public void Trend_strategy_sells_when_the_averages_cross_back()
    {
        var closes = new decimal[] { 10, 10, 10, 10, 11, 12, 13, 14, 13, 11, 9, 8, 7 };
        var r = Run(new CseSmaTrendStrategy("TEST", fast: 2, slow: 4), Daily("TEST", closes), warmupDays: 1);

        Assert.Equal(1, r.Buys);
        Assert.Equal(1, r.Sells);
        Assert.Equal("SELL", r.Trades[0].Side); // newest first
        Assert.True(r.FeesPaid > 0);
    }

    [Fact]
    public void Max_drawdown_is_the_largest_fall_from_a_peak()
    {
        Assert.Equal(50m, BacktestEngine.MaxDrawdown(new[] { 100m, 120m, 60m, 130m, 110m }));
        Assert.Equal(0m, BacktestEngine.MaxDrawdown(new[] { 1m, 2m, 3m }));
    }

    [Fact]
    public void Equity_curve_is_downsampled_but_keeps_the_last_point()
    {
        var points = Enumerable.Range(0, 1000)
            .Select(i => new EquityPoint(Start.AddDays(i), i, i))
            .ToList();
        var d = BacktestEngine.Downsample(points, 400);

        Assert.True(d.Count <= 401);
        Assert.Equal(999m, d[^1].Equity);
    }

    [Fact]
    public void Candle_budget_counts_warm_up_and_every_feed()
    {
        var feeds = new StrategyFeeds { Candles = [new("A", "1h"), new("B", "1h")], WarmupCandles = 100 };
        Assert.Equal(2 * (24 + 100), BacktestService.CandlesNeeded(feeds, Start, Start.AddDays(1)));
    }

    [Fact]
    public void Every_catalog_strategy_can_be_created()
    {
        foreach (var s in BacktestService.Catalog)
        {
            var strategy = s.Create(s.Market == "cse" ? "JKH.N0000" : null);
            Assert.NotEmpty(strategy.Feeds.Candles);
            Assert.Empty(strategy.Feeds.Depth);
            Assert.Empty(strategy.Feeds.AggTrades);
            Assert.Empty(strategy.Feeds.Funding);
        }
    }
}
