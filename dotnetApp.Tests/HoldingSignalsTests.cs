using dotnetApp.Application.Services.HoldingAlerts;

namespace dotnetApp.Tests;

/// <summary>The checks behind smarter alerts on holdings: a wrong threshold means spam or silence.</summary>
public class HoldingSignalsTests
{
    [Theory]
    [InlineData(5.0, 5.0, true)]
    [InlineData(-6.2, 5.0, true)]
    [InlineData(4.99, 5.0, false)]
    [InlineData(10.0, 0.0, false)]
    public void Percent_move_fires_in_either_direction_at_the_threshold(double change, double threshold, bool expected)
    {
        Assert.Equal(expected, HoldingSignals.IsPercentMove((decimal)change, (decimal)threshold));
    }

    [Fact]
    public void Volume_spike_compares_today_with_the_20_day_average()
    {
        var prior = Enumerable.Repeat(10_000L, 20).ToList();

        Assert.Equal(3.5m, HoldingSignals.VolumeSpikeMultiple(35_000, prior, 3m));
        Assert.Null(HoldingSignals.VolumeSpikeMultiple(29_999, prior, 3m));
    }

    [Fact]
    public void Volume_spike_only_averages_the_most_recent_20_days()
    {
        // 20 recent days at 10k, then a busy older stretch that must not raise the baseline.
        var prior = Enumerable.Repeat(10_000L, 20).Concat(Enumerable.Repeat(1_000_000L, 40)).ToList();

        Assert.Equal(3m, HoldingSignals.VolumeSpikeMultiple(30_000, prior, 3m));
    }

    [Fact]
    public void Volume_spike_needs_enough_history_and_real_trading()
    {
        Assert.Null(HoldingSignals.VolumeSpikeMultiple(100_000, Enumerable.Repeat(10_000L, 5).ToList(), 3m));
        Assert.Null(HoldingSignals.VolumeSpikeMultiple(50_000, Enumerable.Repeat(500L, 20).ToList(), 3m));
        Assert.Null(HoldingSignals.VolumeSpikeMultiple(0, Enumerable.Repeat(10_000L, 20).ToList(), 3m));
    }

    [Fact]
    public void Fifty_two_week_break_detects_new_highs_and_lows()
    {
        var highs = Enumerable.Repeat(120m, 200).ToList();
        var lows = Enumerable.Repeat(80m, 200).ToList();

        Assert.Equal(1, HoldingSignals.FiftyTwoWeekBreak(121m, 110m, highs, lows));
        Assert.Equal(-1, HoldingSignals.FiftyTwoWeekBreak(90m, 79m, highs, lows));
        Assert.Equal(0, HoldingSignals.FiftyTwoWeekBreak(120m, 80m, highs, lows));
    }

    [Fact]
    public void Fifty_two_week_break_ignores_untraded_days_and_short_history()
    {
        var highs = Enumerable.Repeat(120m, 200).ToList();
        var lows = Enumerable.Repeat(80m, 199).Append(0m).ToList();

        // A zero low is an untraded day, not a real low to beat.
        Assert.Equal(0, HoldingSignals.FiftyTwoWeekBreak(100m, 85m, highs, lows));
        // Not enough history for a meaningful range.
        Assert.Equal(0, HoldingSignals.FiftyTwoWeekBreak(500m, 1m, highs.Take(30).ToList(), lows.Take(30).ToList()));
    }

    [Theory]
    [InlineData("COMB.N0000", "COMB.N0000", true)]
    [InlineData("COMB", "COMB.N0000", true)]
    [InlineData("comb.x0000", "COMB.N0000", true)]
    [InlineData("COMD.N0000", "COMB.N0000", false)]
    [InlineData("BTCUSDT", "BTCUSDT", true)]
    [InlineData("BTC", "BTCUSDT", false)]
    public void News_matches_cse_holdings_by_base_code(string mentioned, string holding, bool expected)
    {
        Assert.Equal(expected, HoldingSignals.MentionsSymbol(new[] { mentioned }, holding));
    }
}
