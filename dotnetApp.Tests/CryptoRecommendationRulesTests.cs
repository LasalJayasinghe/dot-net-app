using dotnetApp.Application.Services.Recommendations.Crypto;

namespace dotnetApp.Tests;

public class CryptoRecommendationRulesTests
{
    private static readonly CryptoRecommendationOptions Options = new();

    /// <summary>Daily candles from 1 June 2026: close moves by the pattern, high/low are close ± 1%.</summary>
    internal static List<CryptoBar> Bars(int count, decimal start, decimal[] pattern, decimal quoteVolume = 20_000_000m)
    {
        var day = new DateOnly(2026, 6, 1);
        var close = start;
        var bars = new List<CryptoBar>();
        for (var i = 0; i < count; i++)
        {
            if (i > 0) close *= 1 + pattern[(i - 1) % pattern.Length] / 100m;
            bars.Add(new CryptoBar(day.AddDays(i), close, close * 1.01m, close * 0.99m, close, quoteVolume));
        }
        return bars;
    }

    private static readonly decimal[] Up = [1.5m, 1m, -1m, -0.5m];
    private static readonly decimal[] Flat = [0m];

    /// <summary>A healthy coin in an uptrend, sitting well under its 60-day high.</summary>
    private static CryptoAnalysis Good(Action<CryptoAnalysisBuilder>? change = null)
    {
        var b = new CryptoAnalysisBuilder();
        change?.Invoke(b);
        return new CryptoAnalysis
        {
            Symbol = "SOLUSDT",
            Date = new DateOnly(2026, 12, 30),
            Close = 100m,
            Atr = 4m,
            Sma20 = 98m,
            Sma50 = b.Sma50,
            Sma100 = 85m,
            Rsi = b.Rsi,
            SwingLow20 = 95m,
            High60 = b.High60,
            MedianQuoteVolume = 50_000_000m,
            Liquid = b.Liquid,
            RecentPump = b.Pump,
            Score = b.Score,
        };
    }

    private sealed class CryptoAnalysisBuilder
    {
        public decimal Sma50 = 90m;
        public decimal Rsi = 55m;
        public decimal High60 = 130m;
        public bool Liquid = true;
        public bool Pump;
        public int Score = 70;
    }

    [Fact]
    public void Net_return_counts_fee_and_slippage_on_both_sides()
    {
        var net = CryptoRecommendationRules.NetReturnPercent(100m, 110m, Options);
        // 0.1% fee + 0.05% slippage on each side.
        var expected = Math.Round((110m * 0.9985m - 100m * 1.0015m) / (100m * 1.0015m) * 100m, 4);
        Assert.Equal(expected, net);
        Assert.True(net < 10m);
        Assert.True(CryptoRecommendationRules.NetReturnPercent(100m, 100m, Options) < 0m);
    }

    [Fact]
    public void Prices_round_down_to_the_tick_size()
    {
        Assert.Equal(1.23m, CryptoRecommendationRules.RoundDown(1.2399m, 0.01m));
        Assert.Equal(87_000.5m, CryptoRecommendationRules.RoundDown(87_000.57m, 0.5m));
        // No tick size known: keep 8 significant digits, so small coins keep their price.
        Assert.Equal(0.000012345678m, CryptoRecommendationRules.RoundDown(0.0000123456789m, 0m));
    }

    [Fact]
    public void Trade_buys_near_support_with_a_capped_stop_and_a_target_at_least_twice_the_risk()
    {
        var plan = CryptoRecommendationRules.BuildTrade(Good(), weakMarket: false, tickSize: 0.01m, Options, out var why);

        Assert.Null(why);
        Assert.NotNull(plan);
        Assert.Equal(96m, plan!.BuyPrice);      // close − 1 ATR, above the 20-day low
        Assert.Equal(88m, plan.StopLoss);        // 2 ATR below the buy price
        Assert.Equal(120m, plan.TargetPrice);    // 3 × the risk, under the 60-day high
        Assert.Equal(CryptoRecommendationRules.NetReturnPercent(96m, 120m, Options), plan.NetGainAtTarget);
        Assert.True(plan.NetLossAtStop < 0m);
        Assert.True(plan.StopLoss >= plan.BuyPrice * (1 - Options.MaxStopPercent / 100m));
    }

    [Fact]
    public void Weak_bitcoin_lowers_the_buy_price()
    {
        var plan = CryptoRecommendationRules.BuildTrade(Good(), weakMarket: true, tickSize: 0.01m, Options, out _);
        Assert.NotNull(plan);
        Assert.Equal(94m, plan!.BuyPrice);
        Assert.Contains(plan.Reasons, r => r.Code == "weak-market");
    }

    [Fact]
    public void Stop_is_capped_for_very_volatile_coins()
    {
        var a = Good();
        var wild = new CryptoAnalysis
        {
            Symbol = a.Symbol, Date = a.Date, Close = 100m, Atr = 12m, Sma20 = 95m, Sma50 = 80m, Sma100 = 70m, Rsi = 55m,
            SwingLow20 = 85m, High60 = 200m, MedianQuoteVolume = a.MedianQuoteVolume, Liquid = true, Score = 70,
        };
        var plan = CryptoRecommendationRules.BuildTrade(wild, false, 0.01m, Options, out _);
        Assert.NotNull(plan);
        Assert.Equal(88m, plan!.BuyPrice);
        Assert.Equal(74.8m, plan.StopLoss); // 15% below, not 2 × 12 below
    }

    [Theory]
    [InlineData("illiquid")]
    [InlineData("pump")]
    [InlineData("score")]
    [InlineData("below-sma50")]
    [InlineData("overbought")]
    [InlineData("target-close")]
    public void No_pick_when_a_rule_fails(string rule)
    {
        var a = Good(b =>
        {
            switch (rule)
            {
                case "illiquid": b.Liquid = false; break;
                case "pump": b.Pump = true; break;
                case "score": b.Score = 50; break;
                case "below-sma50": b.Sma50 = 101m; break;
                case "overbought": b.Rsi = 75m; break;
                case "target-close": b.High60 = 105m; break;
            }
        });
        var plan = CryptoRecommendationRules.BuildTrade(a, false, 0.01m, Options, out var why);
        Assert.Null(plan);
        Assert.False(string.IsNullOrEmpty(why));
    }

    [Fact]
    public void Analyze_needs_enough_history()
    {
        var bars = Bars(Options.MinHistoryDays - 1, 100m, Up);
        Assert.Null(CryptoRecommendationRules.Analyze("NEWUSDT", bars, Bars(200, 50_000m, Flat), Options));
    }

    [Fact]
    public void Analyze_applies_the_liquidity_floor()
    {
        var btc = Bars(160, 50_000m, Flat);
        var thin = CryptoRecommendationRules.Analyze("THINUSDT", Bars(160, 1m, Up, quoteVolume: 1_000_000m), btc, Options);
        var busy = CryptoRecommendationRules.Analyze("BUSYUSDT", Bars(160, 1m, Up, quoteVolume: 20_000_000m), btc, Options);

        Assert.NotNull(thin);
        Assert.False(thin!.Liquid);
        Assert.Contains(thin.Reasons, r => r.Code == "illiquid");
        Assert.NotNull(busy);
        Assert.True(busy!.Liquid);
        Assert.InRange(busy.Score, 0, 100);
    }

    [Fact]
    public void Analyze_spots_a_recent_pump()
    {
        var bars = Bars(160, 10m, Flat);
        var last = bars[^1];
        bars[^1] = last with { Close = last.Close * 1.5m, High = last.Close * 1.55m };
        var a = CryptoRecommendationRules.Analyze("PUMPUSDT", bars, Bars(160, 50_000m, Flat), Options);

        Assert.NotNull(a);
        Assert.True(a!.RecentPump);
        Assert.Null(CryptoRecommendationRules.BuildTrade(a, false, 0.0001m, Options, out _));
    }

    [Fact]
    public void Uptrend_scores_higher_than_downtrend()
    {
        var btc = Bars(160, 50_000m, Flat);
        var up = CryptoRecommendationRules.Analyze("UPUSDT", Bars(160, 1m, Up), btc, Options)!;
        var down = CryptoRecommendationRules.Analyze("DOWNUSDT", Bars(160, 1m, [-1.5m, -1m, 1m, 0.5m]), btc, Options)!;

        Assert.True(up.Close > up.Sma50);
        Assert.True(down.Close < down.Sma50);
        Assert.True(up.Score > down.Score);
        Assert.Contains(down.Reasons, r => r.Code == "below-sma50");
    }

    [Fact]
    public void Weak_market_when_bitcoin_is_below_its_50_day_average()
    {
        Assert.False(CryptoRecommendationRules.WeakMarket(Bars(60, 50_000m, [1m])));
        Assert.True(CryptoRecommendationRules.WeakMarket(Bars(60, 50_000m, [-1m])));
    }
}
