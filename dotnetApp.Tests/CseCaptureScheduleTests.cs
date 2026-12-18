using dotnetApp.Application.Services;

namespace dotnetApp.Tests;

/// <summary>
/// When Stocks portfolios are snapshotted (PortfolioSnapshotService.IsCseCaptureSlot): only on weekday
/// quarter-hours in the CSE session while the market reports open, plus a 14:45 closing capture on a day
/// the market did open. Colombo is UTC+05:30.
/// </summary>
public class CseCaptureScheduleTests
{
    // Wednesday 16 Dec 2026 and Saturday 19 Dec 2026.
    private static readonly DateOnly Wednesday = new(2026, 12, 16);
    private static readonly DateOnly Saturday = new(2026, 12, 19);

    /// <summary>UTC instant for a Colombo wall-clock time.</summary>
    private static DateTime Colombo(DateOnly day, int hour, int minute) =>
        DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(hour, minute)) - TimeSpan.FromMinutes(330), DateTimeKind.Utc);

    private static MarketStatus Status(bool isOpen, bool isTradingDay, DateTime updatedAtUtc) =>
        new() { IsOpen = isOpen, IsTradingDay = isTradingDay, UpdatedAt = updatedAtUtc };

    [Fact]
    public void Test_dates_fall_on_the_expected_weekdays()
    {
        Assert.Equal(DayOfWeek.Wednesday, Wednesday.DayOfWeek);
        Assert.Equal(DayOfWeek.Saturday, Saturday.DayOfWeek);
    }

    [Theory]
    [InlineData(9, 30)]
    [InlineData(11, 15)]
    [InlineData(14, 30)]
    public void Captures_inside_the_session_while_open(int hour, int minute)
    {
        var slot = Colombo(Wednesday, hour, minute);
        Assert.True(PortfolioSnapshotService.IsCseCaptureSlot(slot, Status(true, true, slot), slot));
    }

    [Fact]
    public void Skips_a_session_slot_when_the_market_reports_closed()
    {
        var slot = Colombo(Wednesday, 11, 0);
        Assert.False(PortfolioSnapshotService.IsCseCaptureSlot(slot, Status(false, false, slot), slot));
    }

    [Theory]
    [InlineData(9, 15)]
    [InlineData(15, 0)]
    [InlineData(20, 0)]
    [InlineData(2, 0)]
    public void Skips_slots_outside_the_session(int hour, int minute)
    {
        var slot = Colombo(Wednesday, hour, minute);
        Assert.False(PortfolioSnapshotService.IsCseCaptureSlot(slot, Status(true, true, slot), slot));
    }

    [Fact]
    public void Skips_weekends_even_if_the_status_says_open()
    {
        var slot = Colombo(Saturday, 11, 0);
        Assert.False(PortfolioSnapshotService.IsCseCaptureSlot(slot, Status(true, true, slot), slot));
    }

    [Fact]
    public void Takes_the_closing_capture_on_a_trading_day()
    {
        var slot = Colombo(Wednesday, 14, 45);
        Assert.True(PortfolioSnapshotService.IsCseCaptureSlot(slot, Status(false, true, slot), slot));
    }

    [Fact]
    public void Skips_the_closing_capture_on_a_holiday()
    {
        var slot = Colombo(Wednesday, 14, 45);
        Assert.False(PortfolioSnapshotService.IsCseCaptureSlot(slot, Status(false, false, slot), slot));
    }

    [Fact]
    public void Distrusts_a_market_status_older_than_30_minutes()
    {
        var slot = Colombo(Wednesday, 11, 0);
        var stale = Status(true, true, slot.AddMinutes(-31));
        Assert.False(PortfolioSnapshotService.IsCseCaptureSlot(slot, stale, slot));
    }

    [Fact]
    public void Skips_when_no_market_status_was_ever_saved()
    {
        var slot = Colombo(Wednesday, 11, 0);
        Assert.False(PortfolioSnapshotService.IsCseCaptureSlot(slot, null, slot));
    }

    [Theory]
    [InlineData("2026-12-16T10:07:33Z", "2026-12-16T10:00:00Z")]
    [InlineData("2026-12-16T10:15:00Z", "2026-12-16T10:15:00Z")]
    [InlineData("2026-12-16T23:59:59Z", "2026-12-16T23:45:00Z")]
    public void Truncates_to_the_quarter_hour(string input, string expected)
    {
        var parsed = DateTime.Parse(input, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        var want = DateTime.Parse(expected, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(want, PortfolioSnapshotService.Truncate(parsed, TimeSpan.FromMinutes(15)));
    }
}
