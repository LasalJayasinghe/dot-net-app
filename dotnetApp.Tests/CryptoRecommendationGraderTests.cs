using dotnetApp.Application.Services.Recommendations.Crypto;
using dotnetApp.Domain.Entities;

namespace dotnetApp.Tests;

public class CryptoRecommendationGraderTests
{
    private static readonly CryptoRecommendationOptions Options = new();
    private static readonly DateOnly Day0 = new(2026, 12, 1);

    private static CryptoRecommendation Pick(string symbol = "SOLUSDT") => new()
    {
        Symbol = symbol,
        BaseAsset = symbol[..^4],
        CandleDate = Day0,
        PriceAtCreate = 102m,
        BuyPrice = 100m,
        StopLoss = 92m,
        TargetPrice = 120m,
        BuyBy = Day0.AddDays(Options.BuyWithinDays),
        BtcAtCreate = 90_000m,
    };

    private static CryptoBar Bar(int day, decimal open, decimal high, decimal low, decimal close) =>
        new(Day0.AddDays(day), open, high, low, close, 10_000_000m);

    /// <summary>Bitcoin flat at 90,000 for the given number of days.</summary>
    private static List<CryptoBar> FlatBtc(int days = 60) =>
        Enumerable.Range(0, days + 1).Select(d => Bar(d, 90_000m, 90_500m, 89_500m, 90_000m)).ToList();

    [Fact]
    public void Enters_at_the_buy_price_and_closes_at_the_target_after_costs()
    {
        var bars = new List<CryptoBar>
        {
            Bar(1, 102, 104, 101, 103),      // not reached
            Bar(2, 101, 102, 99, 100),       // bought at 100
            Bar(3, 101, 110, 100, 108),
            Bar(4, 109, 121, 108, 119),      // target 120
        };
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(4), Options);

        Assert.Equal(RecommendationStatus.HitTarget, r.Status);
        Assert.Equal(Day0.AddDays(2), r.EnteredOn);
        Assert.Equal(100m, r.EntryPrice);
        Assert.Equal(120m, r.ExitPrice);
        Assert.Equal(CryptoRecommendationRules.NetReturnPercent(100m, 120m, Options), r.NetReturnPercent);
        Assert.Equal(0m, r.BtcReturnPercent);
        Assert.True(r.BeatBtc);
    }

    [Fact]
    public void Opening_below_the_buy_price_fills_at_the_open()
    {
        var bars = new List<CryptoBar> { Bar(1, 97, 99, 95, 98) };
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(1), Options);

        Assert.Equal(RecommendationStatus.Entered, r.Status);
        Assert.Equal(97m, r.EntryPrice);
        Assert.Equal(Day0.AddDays(1 + Options.MaxHoldDays), r.HoldUntil);
    }

    [Fact]
    public void Stop_touched_on_the_buy_day_counts_as_stopped()
    {
        var bars = new List<CryptoBar> { Bar(1, 101, 125, 90, 100) }; // touches buy, stop and target
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(1), Options);

        Assert.Equal(RecommendationStatus.HitStop, r.Status);
        Assert.Equal(92m, r.ExitPrice);
        Assert.True(r.NetReturnPercent < 0m);
        Assert.False(r.BeatBtc);
    }

    [Fact]
    public void Gap_below_the_stop_exits_at_the_open()
    {
        var bars = new List<CryptoBar>
        {
            Bar(1, 101, 102, 99, 101),  // bought at 100
            Bar(2, 88, 90, 85, 87),     // opened under the 92 stop
        };
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(2), Options);

        Assert.Equal(RecommendationStatus.HitStop, r.Status);
        Assert.Equal(88m, r.ExitPrice);
    }

    [Fact]
    public void A_day_touching_both_stop_and_target_counts_as_the_stop()
    {
        var bars = new List<CryptoBar>
        {
            Bar(1, 101, 102, 99, 101),
            Bar(2, 105, 125, 90, 110),
        };
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(2), Options);
        Assert.Equal(RecommendationStatus.HitStop, r.Status);
    }

    [Fact]
    public void Missed_when_the_buy_price_is_not_reached_in_time()
    {
        var bars = Enumerable.Range(1, Options.BuyWithinDays + 2).Select(d => Bar(d, 105, 107, 103, 106)).ToList();
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(Options.BuyWithinDays + 2), Options);

        Assert.Equal(RecommendationStatus.Missed, r.Status);
        Assert.Equal(r.BuyBy, r.ClosedOn);
        Assert.Null(r.NetReturnPercent);
    }

    [Fact]
    public void Missed_when_the_pair_stopped_trading()
    {
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, new List<CryptoBar>(), FlatBtc(), Day0.AddDays(Options.BuyWithinDays + 1), Options);
        Assert.Equal(RecommendationStatus.Missed, r.Status);
    }

    [Fact]
    public void Closed_at_the_close_after_the_longest_holding_time()
    {
        var bars = new List<CryptoBar> { Bar(1, 101, 102, 99, 101) };
        bars.AddRange(Enumerable.Range(2, Options.MaxHoldDays + 1).Select(d => Bar(d, 104, 106, 103, 105)));
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(Options.MaxHoldDays + 2), Options);

        Assert.Equal(RecommendationStatus.Expired, r.Status);
        Assert.Equal(Day0.AddDays(1 + Options.MaxHoldDays), r.ClosedOn);
        Assert.Equal(105m, r.ExitPrice);
    }

    [Fact]
    public void Compared_with_bitcoin_over_the_same_days()
    {
        var bars = new List<CryptoBar>
        {
            Bar(1, 101, 102, 99, 101),   // bought at 100
            Bar(2, 110, 121, 109, 119),  // target 120: about +19.6% after costs
        };
        var btc = new List<CryptoBar>
        {
            Bar(0, 90_000, 90_000, 90_000, 90_000),
            Bar(1, 90_000, 90_000, 90_000, 100_000),
            Bar(2, 100_000, 130_000, 100_000, 125_000), // +25% from the entry day's close
        };
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, btc, Day0.AddDays(2), Options);

        Assert.Equal(RecommendationStatus.HitTarget, r.Status);
        Assert.Equal(25m, r.BtcReturnPercent);
        Assert.False(r.BeatBtc);
    }

    [Fact]
    public void Bitcoin_picks_have_no_bitcoin_comparison()
    {
        var bars = new List<CryptoBar>
        {
            Bar(1, 101, 102, 99, 101),
            Bar(2, 110, 121, 109, 119),
        };
        var r = Pick("BTCUSDT");
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(2), Options);

        Assert.Equal(RecommendationStatus.HitTarget, r.Status);
        Assert.Null(r.BtcReturnPercent);
        Assert.Null(r.BeatBtc);
    }

    [Fact]
    public void Grading_again_gives_the_same_answer()
    {
        var bars = new List<CryptoBar> { Bar(1, 101, 102, 99, 101), Bar(2, 105, 121, 104, 119) };
        var r = Pick();
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(2), Options);
        var first = (r.Status, r.EntryPrice, r.ExitPrice, r.NetReturnPercent);
        CryptoRecommendationGrader.GradePick(r, bars, FlatBtc(), Day0.AddDays(2), Options);
        Assert.Equal(first, (r.Status, r.EntryPrice, r.ExitPrice, r.NetReturnPercent));
    }
}
