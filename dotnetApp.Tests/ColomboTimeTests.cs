using dotnetApp.Domain.Common;

namespace dotnetApp.Tests;

public class ColomboTimeTests
{
    [Fact]
    public void Cse_midnight_timestamps_map_to_the_colombo_date_not_the_utc_one()
    {
        // Midnight 16 Dec 2026 in Colombo is 18:30 UTC on 15 Dec.
        var ms = new DateTimeOffset(2026, 12, 15, 18, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal(new DateTime(2026, 12, 16), ColomboTime.DateFromUnixMilliseconds(ms));
    }

    [Fact]
    public void Session_hours_are_09_30_to_14_30()
    {
        Assert.Equal(new TimeOnly(9, 30), CseSession.Open);
        Assert.Equal(new TimeOnly(14, 30), CseSession.Close);
    }
}
