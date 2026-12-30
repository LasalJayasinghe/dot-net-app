using dotnetApp.Application.Services.Recommendations;
using dotnetApp.Domain.Entities;

namespace dotnetApp.Tests;

public class RecommendationRulesTests
{
    private static readonly RecommendationOptions Options = new();

    /// <summary>Weekday dates from a Monday.</summary>
    internal static List<DateOnly> Weekdays(int count, DateOnly? start = null)
    {
        var d = start ?? new DateOnly(2026, 1, 5);
        var list = new List<DateOnly>();
        while (list.Count < count)
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) list.Add(d);
            d = d.AddDays(1);
        }
        return list;
    }

    /// <summary>A repeating pattern of daily close changes; high/low are close ± 1.</summary>
    internal static List<DayBar> Bars(int count, decimal start, decimal[] pattern, long volume = 100_000, List<DateOnly>? dates = null)
    {
        dates ??= Weekdays(count);
        var close = start;
        var bars = new List<DayBar>();
        for (var i = 0; i < count; i++)
        {
            if (i > 0) close += pattern[(i - 1) % pattern.Length];
            bars.Add(new DayBar(dates[i], null, close + 1, close - 1, close, volume, null));
        }
        return bars;
    }

    internal static MarketContext Market(IEnumerable<DateOnly> calendar, decimal aspi = 10_000m) =>
        new(10m, 1m, 3m, false, calendar.ToList(), calendar.ToDictionary(d => d, _ => aspi));

    private static readonly decimal[] Up = [2m, 2m, -1.5m, -1m];
    private static readonly decimal[] Down = [-2m, -2m, 1.5m, 1m];

    private static readonly StockFundamentals GoodFundamentals = new(200m, true, 29m, true, 0.3m, true);
    private static readonly DividendRecord GoodDividends = new([10m, 9.8m, 9.5m, 9m], 4);

    private static StockAnalysis AnalyzeUp(StockFundamentals? f = null, DividendRecord? d = null, long volume = 100_000)
    {
        var bars = Bars(120, 100m, Up, volume);
        return RecommendationRules.Analyze("TEST.N0000", bars, f, d, Market(bars.Select(b => b.Date)), Options)!;
    }

    [Fact]
    public void Net_return_is_zero_at_the_break_even_price()
    {
        var bes = dotnetApp.Domain.Common.CseFees.BreakEvenPrice(100m);
        Assert.Equal(0m, Math.Round(RecommendationRules.NetReturnPercent(100m, bes), 6));
        Assert.True(RecommendationRules.NetReturnPercent(100m, 102m) < 0); // a 2% rise still loses after fees
    }

    [Fact]
    public void Too_little_history_gives_no_analysis()
    {
        var bars = Bars(30, 100m, Up);
        Assert.Null(RecommendationRules.Analyze("TEST.N0000", bars, null, null, Market(bars.Select(b => b.Date)), Options));
    }

    [Fact]
    public void Strong_cheap_liquid_uptrend_scores_high_and_gets_a_trade()
    {
        var a = AnalyzeUp(GoodFundamentals, GoodDividends);
        Assert.True(a.Liquid);
        Assert.False(a.PossibleCorporateAction);
        Assert.True(a.Score >= 80, $"score {a.Score}");
        Assert.Contains(a.Reasons, r => r.Code == "pe-below-market");

        var plan = RecommendationRules.BuildTrade(a, weakMarket: false, Options, out var whyNot);
        Assert.NotNull(plan);
        Assert.Null(whyNot);
        Assert.True(plan!.StopLoss < plan.BuyPrice && plan.BuyPrice <= a.Close && plan.TargetPrice > plan.BuyPrice);
        Assert.True(plan.TargetPrice!.Value - plan.BuyPrice >= Options.MinRewardToRisk * (plan.BuyPrice - plan.StopLoss));
        Assert.True(plan.NetGainAtTarget >= Options.MinNetGainPercent);
        Assert.True(plan.StopLoss >= plan.BuyPrice * (1 - Options.MaxStopTradePercent / 100m));
        Assert.True(plan.NetLossAtStop < 0);
        Assert.Equal(0m, plan.BuyPrice % Options.PriceStep);
    }

    [Fact]
    public void Weak_market_sets_a_lower_buy_price()
    {
        var a = AnalyzeUp(GoodFundamentals, GoodDividends);
        var normal = RecommendationRules.BuildTrade(a, false, Options, out _)!;
        var weak = RecommendationRules.BuildTrade(a, true, Options, out _);
        Assert.NotNull(weak);
        Assert.True(weak!.BuyPrice < normal.BuyPrice);
    }

    [Fact]
    public void Thinly_traded_stock_gets_no_pick()
    {
        var a = AnalyzeUp(GoodFundamentals, GoodDividends, volume: 100);
        Assert.False(a.Liquid);
        Assert.Null(RecommendationRules.BuildTrade(a, false, Options, out var whyNot));
        Assert.Equal("illiquid", whyNot);
        Assert.Null(RecommendationRules.BuildLongTermHold(a, GoodFundamentals, GoodDividends, Market(Weekdays(120)), Options, out _));
    }

    [Fact]
    public void A_big_one_day_jump_is_treated_as_a_possible_corporate_action()
    {
        var bars = Bars(120, 100m, Up);
        var b = bars[80];
        bars[80] = b with { Close = b.Close / 2, Low = b.Close / 2 - 1 };
        var a = RecommendationRules.Analyze("TEST.N0000", bars, GoodFundamentals, GoodDividends, Market(bars.Select(x => x.Date)), Options)!;
        Assert.True(a.PossibleCorporateAction);
        Assert.Null(RecommendationRules.BuildTrade(a, false, Options, out var whyNot));
        Assert.Equal("possible corporate action", whyNot);
    }

    [Fact]
    public void Steady_high_dividend_stock_qualifies_for_a_long_term_hold()
    {
        var a = AnalyzeUp(GoodFundamentals, GoodDividends);
        var plan = RecommendationRules.BuildLongTermHold(a, GoodFundamentals, GoodDividends, Market(Weekdays(120)), Options, out var whyNot);
        Assert.NotNull(plan);
        Assert.Null(whyNot);
        Assert.Equal(RecommendationRules.RoundDown(plan!.BuyPrice * 0.8m, Options.PriceStep), plan.StopLoss);
        Assert.Contains(plan.Reasons, r => r.Code == "dividend-yield");
    }

    [Fact]
    public void Long_term_hold_needs_the_dividend_floor()
    {
        var lowDividends = new DividendRecord([5m, 5m, 5m, 5m], 4); // about 3.4% at 146
        var a = AnalyzeUp(GoodFundamentals, lowDividends);
        Assert.Null(RecommendationRules.BuildLongTermHold(a, GoodFundamentals, lowDividends, Market(Weekdays(120)), Options, out var whyNot));
        Assert.StartsWith("yield", whyNot);
    }

    [Fact]
    public void Long_term_hold_needs_three_years_of_dividend_history()
    {
        var shortHistory = new DividendRecord([10m, 0m, 0m, 0m], 1);
        var a = AnalyzeUp(GoodFundamentals, shortHistory);
        Assert.Null(RecommendationRules.BuildLongTermHold(a, GoodFundamentals, shortHistory, Market(Weekdays(120)), Options, out var whyNot));
        Assert.Contains("covers 1 of 3", whyNot);
    }

    [Fact]
    public void Long_term_hold_rejects_a_dividend_cut_and_uncovered_dividends()
    {
        var cut = new DividendRecord([9.5m, 10.5m, 10.5m, 10.5m], 4);
        var a = AnalyzeUp(GoodFundamentals, cut);
        Assert.Null(RecommendationRules.BuildLongTermHold(a, GoodFundamentals, cut, Market(Weekdays(120)), Options, out var why1));
        Assert.Equal("dividend was cut", why1);

        var lowEps = GoodFundamentals with { EpsTtm = 5m };
        var b = AnalyzeUp(lowEps, GoodDividends);
        Assert.Null(RecommendationRules.BuildLongTermHold(b, lowEps, GoodDividends, Market(Weekdays(120)), Options, out var why2));
        Assert.Equal("dividend not covered by earnings", why2);
    }

    [Fact]
    public void Falling_stock_that_lags_the_aspi_gets_a_sell_review()
    {
        var bars = Bars(120, 200m, Down);
        var a = RecommendationRules.Analyze("TEST.N0000", bars, null, null, Market(bars.Select(b => b.Date)), Options)!;
        var review = RecommendationRules.ReviewHolding(a, 180m, Options);
        Assert.Equal(HoldingVerdict.Sell, review.Verdict);
        Assert.True(review.StopLoss < a.Close);
        Assert.True(review.TargetPrice >= dotnetApp.Domain.Common.CseFees.BreakEvenPrice(180m));
    }

    [Fact]
    public void Strong_holding_gets_hold_or_add_with_a_target_above_break_even()
    {
        var a = AnalyzeUp(GoodFundamentals, GoodDividends);
        var review = RecommendationRules.ReviewHolding(a, 100m, Options);
        Assert.Contains(review.Verdict, new[] { HoldingVerdict.Add, HoldingVerdict.Hold });
        Assert.True(review.TargetPrice > dotnetApp.Domain.Common.CseFees.BreakEvenPrice(100m));
    }

    [Fact]
    public void Add_weekdays_skips_weekends()
    {
        Assert.Equal(new DateOnly(2026, 1, 12), RecommendationRules.AddWeekdays(new DateOnly(2026, 1, 9), 1)); // Fri → Mon
        Assert.Equal(new DateOnly(2026, 1, 23), RecommendationRules.AddWeekdays(new DateOnly(2026, 1, 9), 10));
    }
}
