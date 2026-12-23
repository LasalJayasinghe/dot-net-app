using dotnetApp.Application.Services.Screens;
using dotnetApp.Jobs;

namespace dotnetApp.Tests;

/// <summary>Saved stock screens: which stocks match, and when the daily alert runs.</summary>
public class ScreenCriteriaTests
{
    private static readonly ScreenRow Bank = new()
    {
        Symbol = "COMB.N0000", Name = "Commercial Bank", Price = 120m,
        PriceToEarnings = 5.5m, PriceToBook = 0.9m, DividendYield = 7.2m, Roe = 16m,
    };

    [Fact]
    public void A_stock_matches_when_it_passes_every_filter()
    {
        var criteria = new[]
        {
            new ScreenCriterion(ScreenField.PriceToEarnings, ScreenOp.Lte, 8m),
            new ScreenCriterion(ScreenField.DividendYield, ScreenOp.Gte, 6m),
        };
        Assert.True(ScreenCriteria.Matches(Bank, criteria));

        var stricter = criteria.Append(new ScreenCriterion(ScreenField.Roe, ScreenOp.Gte, 20m)).ToArray();
        Assert.False(ScreenCriteria.Matches(Bank, stricter));
    }

    [Fact]
    public void Bounds_are_inclusive()
    {
        Assert.True(ScreenCriteria.Matches(Bank, new[] { new ScreenCriterion(ScreenField.PriceToEarnings, ScreenOp.Lte, 5.5m) }));
        Assert.True(ScreenCriteria.Matches(Bank, new[] { new ScreenCriterion(ScreenField.PriceToEarnings, ScreenOp.Gte, 5.5m) }));
    }

    [Fact]
    public void A_missing_figure_never_matches_and_an_empty_screen_matches_nothing()
    {
        Assert.False(ScreenCriteria.Matches(Bank, new[] { new ScreenCriterion(ScreenField.DebtToEquity, ScreenOp.Lte, 1m) }));
        Assert.False(ScreenCriteria.Matches(Bank, Array.Empty<ScreenCriterion>()));
    }

    [Fact]
    public void Criteria_round_trip_through_json_by_name()
    {
        var criteria = new[] { new ScreenCriterion(ScreenField.DividendYield, ScreenOp.Gte, 6.5m) };
        var json = ScreenCriteria.Serialize(criteria);

        Assert.Contains("\"DividendYield\"", json);
        Assert.Contains("\"Gte\"", json);
        Assert.Equal(criteria, ScreenCriteria.Deserialize(json));
        Assert.Empty(ScreenCriteria.Deserialize("not json"));
    }

    [Fact]
    public void Validation_rejects_empty_and_oversized_screens()
    {
        Assert.NotNull(ScreenCriteria.Validate(new List<ScreenCriterion>()));
        Assert.NotNull(ScreenCriteria.Validate(Enumerable.Repeat(
            new ScreenCriterion(ScreenField.Price, ScreenOp.Gte, 1m), ScreenCriteria.MaxCriteria + 1).ToList()));
        Assert.Null(ScreenCriteria.Validate(new[] { new ScreenCriterion(ScreenField.Price, ScreenOp.Gte, 1m) }));
    }

    [Fact]
    public void New_matches_are_the_symbols_that_were_not_there_before()
    {
        Assert.Equal(new[] { "HNB.N0000", "JKH.N0000" },
            ScreenCriteria.NewMatches(new[] { "JKH.N0000", "COMB.N0000", "HNB.N0000" }, new[] { "comb.n0000", "SAMP.N0000" }));
    }

    [Fact]
    public void Daily_check_runs_after_15_00_on_a_day_the_market_traded()
    {
        var at = new DateTime(2026, 12, 23, 15, 5, 0);
        Assert.True(StockScreenJob.ShouldCheck(at, isTradingDay: true, isOpen: false, statusUpdatedColombo: at.AddMinutes(-3)));
        Assert.False(StockScreenJob.ShouldCheck(at.AddHours(-1), true, false, at.AddHours(-1)));
        Assert.False(StockScreenJob.ShouldCheck(at, isTradingDay: false, isOpen: false, statusUpdatedColombo: at));
        Assert.False(StockScreenJob.ShouldCheck(at, isTradingDay: true, isOpen: false, statusUpdatedColombo: at.AddDays(-1)));
    }
}
