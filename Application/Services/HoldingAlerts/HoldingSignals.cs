namespace dotnetApp.Application.Services.HoldingAlerts;

/// <summary>
/// The pure checks behind holding alerts, kept free of the database so they can be unit tested.
/// </summary>
public static class HoldingSignals
{
    /// <summary>Trading days averaged for the volume baseline.</summary>
    public const int VolumeBaselineDays = 20;

    /// <summary>A baseline needs at least this many days, or a new listing would look like a spike.</summary>
    public const int MinVolumeBaselineDays = 10;

    /// <summary>Ignore spikes on securities that barely trade (average under this many shares a day).</summary>
    public const long MinAverageVolume = 1_000;

    /// <summary>A 52-week range needs about half a year of closes to mean anything.</summary>
    public const int Min52WeekDays = 120;

    /// <summary>True when the day's move reaches the threshold in either direction.</summary>
    public static bool IsPercentMove(decimal percentChange, decimal threshold) =>
        threshold > 0 && Math.Abs(percentChange) >= threshold;

    /// <summary>
    /// Today's volume against the average of earlier days. Returns the multiple when it reaches
    /// <paramref name="multiplier"/>, otherwise null.
    /// </summary>
    /// <param name="priorDailyVolumes">Earlier days' share volumes, most recent first; today excluded.</param>
    public static decimal? VolumeSpikeMultiple(long todayVolume, IReadOnlyList<long> priorDailyVolumes, decimal multiplier)
    {
        if (multiplier <= 0 || todayVolume <= 0) return null;

        var window = priorDailyVolumes.Take(VolumeBaselineDays).ToList();
        if (window.Count < MinVolumeBaselineDays) return null;

        var average = (decimal)window.Average();
        if (average < MinAverageVolume) return null;

        var multiple = todayVolume / average;
        return multiple >= multiplier ? decimal.Round(multiple, 1) : null;
    }

    /// <summary>
    /// Whether today's trading broke the prior 52-week range. Returns +1 for a new high, -1 for a new
    /// low, 0 otherwise (or when there isn't enough history).
    /// </summary>
    /// <param name="todayHigh">Today's intraday high (or last price).</param>
    /// <param name="todayLow">Today's intraday low (or last price). Zero means no trade yet.</param>
    /// <param name="priorHighs">Daily highs over the previous 52 weeks, today excluded.</param>
    /// <param name="priorLows">Daily lows over the previous 52 weeks, today excluded.</param>
    public static int FiftyTwoWeekBreak(
        decimal todayHigh, decimal todayLow,
        IReadOnlyCollection<decimal> priorHighs, IReadOnlyCollection<decimal> priorLows)
    {
        if (priorHighs.Count < Min52WeekDays || priorLows.Count < Min52WeekDays) return 0;

        var high = priorHighs.Max();
        if (todayHigh > 0 && todayHigh > high) return 1;

        // A zero low is an untraded day in CSE data, not a real price.
        var positiveLows = priorLows.Where(l => l > 0).ToList();
        if (positiveLows.Count < Min52WeekDays) return 0;
        var low = positiveLows.Min();
        if (todayLow > 0 && todayLow < low) return -1;

        return 0;
    }

    /// <summary>
    /// Whether a news article's ticker list mentions a holding. CSE codes match on the base code
    /// too, so "COMB" in an article matches a holding of "COMB.N0000".
    /// </summary>
    public static bool MentionsSymbol(IEnumerable<string> mentionedTickers, string holdingSymbol)
    {
        var holding = holdingSymbol.Trim().ToUpperInvariant();
        var holdingBase = CseSymbols.BaseOf(holding);
        foreach (var raw in mentionedTickers)
        {
            var t = (raw ?? string.Empty).Trim().ToUpperInvariant();
            if (t.Length == 0) continue;
            if (t == holding) return true;
            if (holding.Contains('.') && CseSymbols.BaseOf(t) == holdingBase) return true;
        }
        return false;
    }
}
