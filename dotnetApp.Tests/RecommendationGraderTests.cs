using dotnetApp.Application.Services.Recommendations;
using dotnetApp.Domain.Entities;

namespace dotnetApp.Tests;

public class RecommendationGraderTests
{
    private static readonly RecommendationOptions Options = new();
    private static readonly DateOnly Day0 = new(2026, 3, 2); // a Monday

    private static List<DateOnly> Calendar(int days) => RecommendationRulesTests.Weekdays(days + 1, Day0);

    private static StockRecommendation Trade() => new()
    {
        Kind = RecommendationKind.Trade,
        SessionDate = Day0,
        Symbol = "TEST.N0000",
        PriceAtCreate = 102m,
        BuyPrice = 100m,
        StopLoss = 95m,
        TargetPrice = 110m,
        BuyBy = RecommendationRules.AddWeekdays(Day0, 10),
        AspiAtCreate = 10_000m,
    };

    private static DayBar Bar(DateOnly d, decimal open, decimal high, decimal low, decimal close) =>
        new(d, open, high, low, close, 1000, null);

    private static decimal NoDividends(DateOnly a, DateOnly b) => 0m;

    [Fact]
    public void Trade_enters_at_the_buy_price_and_closes_at_the_target_after_fees()
    {
        var cal = Calendar(5);
        var bars = new List<DayBar>
        {
            Bar(cal[1], 102, 103, 101, 102),   // not reached
            Bar(cal[2], 100.5m, 101, 99.5m, 100), // bought at 100
            Bar(cal[3], 101, 105, 100, 104),
            Bar(cal[4], 106, 111, 105, 110),   // target 110
        };
        var r = Trade();
        RecommendationGrader.GradePick(r, bars, RecommendationRulesTests.Market(cal), NoDividends, null, Options);

        Assert.Equal(RecommendationStatus.HitTarget, r.Status);
        Assert.Equal(cal[2], r.EnteredOn);
        Assert.Equal(100m, r.EntryPrice);
        Assert.Equal(110m, r.ExitPrice);
        Assert.Equal(RecommendationRules.NetReturnPercent(100m, 110m), r.NetReturnPercent);
        Assert.Equal(0m, r.AspiReturnPercent);
        Assert.True(r.BeatAspi);
    }

    [Fact]
    public void Stop_touched_on_the_buy_day_counts_as_stopped()
    {
        var cal = Calendar(2);
        var bars = new List<DayBar> { Bar(cal[1], 101, 111, 94, 100) }; // touches buy, stop and target
        var r = Trade();
        RecommendationGrader.GradePick(r, bars, RecommendationRulesTests.Market(cal), NoDividends, null, Options);

        Assert.Equal(RecommendationStatus.HitStop, r.Status);
        Assert.Equal(95m, r.ExitPrice);
        Assert.True(r.NetReturnPercent < -5m);
        Assert.False(r.BeatAspi);
    }

    [Fact]
    public void A_gap_below_the_stop_sells_at_the_open()
    {
        var cal = Calendar(3);
        var bars = new List<DayBar>
        {
            Bar(cal[1], 100.5m, 101, 99.5m, 100),
            Bar(cal[2], 90, 91, 89, 90),
        };
        var r = Trade();
        RecommendationGrader.GradePick(r, bars, RecommendationRulesTests.Market(cal), NoDividends, null, Options);
        Assert.Equal(RecommendationStatus.HitStop, r.Status);
        Assert.Equal(90m, r.ExitPrice);
    }

    [Fact]
    public void Pick_is_missed_when_the_buy_price_is_never_reached()
    {
        var cal = Calendar(15);
        var bars = cal.Skip(1).Select(d => Bar(d, 105, 106, 104, 105)).ToList();
        var r = Trade();
        RecommendationGrader.GradePick(r, bars, RecommendationRulesTests.Market(cal), NoDividends, null, Options);
        Assert.Equal(RecommendationStatus.Missed, r.Status);
        Assert.Null(r.NetReturnPercent);
    }

    [Fact]
    public void Grading_twice_gives_the_same_result()
    {
        var cal = Calendar(5);
        var bars = new List<DayBar>
        {
            Bar(cal[1], 100.5m, 101, 99.5m, 100),
            Bar(cal[2], 101, 104, 100, 103),
        };
        var r = Trade();
        var market = RecommendationRulesTests.Market(cal);
        RecommendationGrader.GradePick(r, bars, market, NoDividends, null, Options);
        RecommendationGrader.GradePick(r, bars, market, NoDividends, null, Options);
        Assert.Equal(RecommendationStatus.Entered, r.Status);
        Assert.Equal(cal[1], r.EnteredOn);
        Assert.Equal(RecommendationRules.NetReturnPercent(100m, 103m), RecommendationGrader.UnrealisedPercent(r, 103m));
    }

    [Fact]
    public void Long_term_hold_stop_counts_only_on_a_weekly_close_and_dividends_count()
    {
        var cal = Calendar(10); // Mon 2 Mar … Mon 16 Mar
        var r = new StockRecommendation
        {
            Kind = RecommendationKind.LongTermHold,
            SessionDate = Day0,
            Symbol = "TEST.N0000",
            PriceAtCreate = 100m,
            BuyPrice = 100m,
            StopLoss = 80m,
            TargetPrice = null,
            BuyBy = RecommendationRules.AddWeekdays(Day0, 20),
            AspiAtCreate = 10_000m,
        };
        var bars = new List<DayBar>
        {
            Bar(cal[1], 100, 101, 99, 100), // Tue: bought
            Bar(cal[2], 79, 80, 75, 78),    // Wed: below the stop mid-week, not a week end
            Bar(cal[3], 82, 85, 81, 84),    // Thu
            Bar(cal[4], 84, 86, 83, 85),    // Fri: weekly close above the stop
            Bar(cal[5], 80, 81, 76, 77),    // Mon
            Bar(cal[9], 78, 79, 74, 75),    // Fri: weekly close below the stop → out
        };
        decimal Divs(DateOnly from, DateOnly to) => from < cal[6] && cal[6] <= to ? 4m : 0m;

        RecommendationGrader.GradePick(r, bars, RecommendationRulesTests.Market(cal), Divs, null, Options);
        Assert.Equal(RecommendationStatus.HitStop, r.Status);
        Assert.Equal(cal[9], r.ClosedOn);
        Assert.Equal(75m, r.ExitPrice);
        Assert.Equal(4m * (1 - Options.DividendTaxRate), r.DividendsReceived);
        Assert.Equal(RecommendationRules.NetReturnPercent(100m, 75m, 3.4m), r.NetReturnPercent);
    }

    [Fact]
    public void Sell_review_is_right_when_the_stock_then_lags_the_aspi()
    {
        var cal = Calendar(Options.ReviewGradeAfterSessions + 2);
        var r = new StockRecommendation
        {
            Kind = RecommendationKind.HoldingReview,
            Verdict = HoldingVerdict.Sell,
            SessionDate = Day0,
            Symbol = "TEST.N0000",
            PriceAtCreate = 100m,
            AspiAtCreate = 10_000m,
        };
        var bars = cal.Skip(1).Select(d => Bar(d, 90, 91, 89, 90)).ToList();
        RecommendationGrader.GradeReview(r, bars, RecommendationRulesTests.Market(cal), Options);

        Assert.Equal(RecommendationStatus.Reviewed, r.Status);
        Assert.Equal(-10m, r.NetReturnPercent);
        Assert.True(r.BeatAspi);
    }

    [Fact]
    public void Review_waits_until_enough_sessions_have_passed()
    {
        var cal = Calendar(5);
        var r = new StockRecommendation
        {
            Kind = RecommendationKind.HoldingReview,
            Verdict = HoldingVerdict.Hold,
            SessionDate = Day0,
            PriceAtCreate = 100m,
            AspiAtCreate = 10_000m,
        };
        RecommendationGrader.GradeReview(r, new List<DayBar>(), RecommendationRulesTests.Market(cal), Options);
        Assert.Equal(RecommendationStatus.Waiting, r.Status);
    }
}
