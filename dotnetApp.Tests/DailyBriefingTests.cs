using dotnetApp.Application.Services.Briefing;
using dotnetApp.Domain.Entities;

namespace dotnetApp.Tests;

/// <summary>When the morning briefing goes out, and what it says.</summary>
public class DailyBriefingTests
{
    private static DailyBriefingSettings On(int hour = 8, int minute = 30) =>
        new() { UserId = "u", Enabled = true, SendAt = new TimeOnly(hour, minute), WeekdaysOnly = true };

    // Wednesday 23 Dec 2026, Colombo time.
    private static DateTime Wed(int hour, int minute) => new(2026, 12, 23, hour, minute, 0);

    [Fact]
    public void Due_from_the_send_time_until_the_late_window_closes()
    {
        Assert.False(DailyBriefingService.IsDue(On(), Wed(8, 29)));
        Assert.True(DailyBriefingService.IsDue(On(), Wed(8, 30)));
        Assert.True(DailyBriefingService.IsDue(On(), Wed(11, 29)));
        Assert.False(DailyBriefingService.IsDue(On(), Wed(11, 30)));
    }

    [Fact]
    public void Not_due_when_off_or_already_sent_today()
    {
        var off = On();
        off.Enabled = false;
        Assert.False(DailyBriefingService.IsDue(off, Wed(9, 0)));

        var sent = On();
        sent.LastSentOn = new DateOnly(2026, 12, 23);
        Assert.False(DailyBriefingService.IsDue(sent, Wed(9, 0)));

        sent.LastSentOn = new DateOnly(2026, 12, 22);
        Assert.True(DailyBriefingService.IsDue(sent, Wed(9, 0)));
    }

    [Fact]
    public void Weekends_are_skipped_only_when_asked()
    {
        var saturday = new DateTime(2026, 12, 26, 9, 0, 0);
        Assert.False(DailyBriefingService.IsDue(On(), saturday));

        var everyDay = On();
        everyDay.WeekdaysOnly = false;
        Assert.True(DailyBriefingService.IsDue(everyDay, saturday));
    }

    [Fact]
    public void Text_lists_each_section_that_has_something()
    {
        var b = new DailyBriefing
        {
            Date = new DateOnly(2026, 12, 23),
            HoldingCount = 4,
            NetWorthLkr = 1_234_567m,
            DayProfitLossLkr = -12_345m,
            DayProfitLossPercent = -0.99m,
            Movers = new[] { new BriefingMover("COMB.N0000", "Commercial Bank", -4.2m, -8_000m) },
            Dividends = new[]
            {
                new BriefingDividend("JKH", "John Keells Holdings", 0.5m, new DateTime(2026, 12, 30), new DateTime(2027, 1, 8)),
            },
            HoldingAlertsLast24h = 2,
        };

        var text = b.ToText();
        Assert.Contains("Net worth: LKR 1,234,567", text);
        Assert.Contains("Last session: −12,345 LKR (−0.99%)", text);
        Assert.Contains("• COMB −4.2% (−8,000 LKR)", text);
        Assert.Contains("• JKH LKR 0.5/share, record date 30 Dec, paid 8 Jan", text);
        Assert.Contains("2 holding alerts", text);
        Assert.DoesNotContain("News on your holdings", text);

        Assert.Equal("Net worth LKR 1,234,567 (−1.0% last session). Biggest move: COMB −4.2%. 1 dividend coming.", b.ToPushBody());
    }

    [Fact]
    public void Empty_portfolio_gets_a_short_note()
    {
        var b = new DailyBriefing { Date = new DateOnly(2026, 12, 23) };
        Assert.Contains("no holdings yet", b.ToText());
        Assert.StartsWith("No holdings yet", b.ToPushBody());
    }
}
