using System.Globalization;
using dotnetApp.Domain.Entities;

namespace dotnetApp.Application.Services.Recommendations;

/// <summary>
/// Grades saved picks against the stored daily prices, with no database. Each call replays the pick from
/// the session after it was made, so running it again on the same data gives the same answer.
/// Nothing here trades: it only records what would have happened.
/// </summary>
public static class RecommendationGrader
{
    /// <summary>
    /// Replays a trade or long-term hold over <paramref name="barsAfter"/> (the stock's sessions after
    /// <see cref="StockRecommendation.SessionDate"/>, oldest first).
    /// </summary>
    /// <param name="calendar">Market sessions (oldest first), to spot week ends and the latest session.</param>
    /// <param name="dividendsPerShare">Gross dividends per share with a record date in (from, to].</param>
    /// <param name="holdRuleBrokenOn">For long-term holds: the session a hold rule broke (e.g. a dividend cut), if any.</param>
    public static void GradePick(
        StockRecommendation r,
        IReadOnlyList<DayBar> barsAfter,
        MarketContext market,
        Func<DateOnly, DateOnly, decimal> dividendsPerShare,
        DateOnly? holdRuleBrokenOn,
        RecommendationOptions o)
    {
        if (r.Kind == RecommendationKind.HoldingReview || r.BuyPrice is not { } buy || r.StopLoss is not { } stop) return;

        Reset(r);
        var lastSession = market.Calendar.Count > 0 ? market.Calendar[^1] : (barsAfter.Count > 0 ? barsAfter[^1].Date : r.SessionDate);
        var isHold = r.Kind == RecommendationKind.LongTermHold;

        foreach (var bar in barsAfter)
        {
            if (bar.Date <= r.SessionDate) continue;

            if (r.Status == RecommendationStatus.Waiting)
            {
                if (r.BuyBy is { } buyBy && bar.Date > buyBy)
                {
                    Miss(r, buyBy);
                    return;
                }
                if (bar.Low > buy) continue;

                // Filled at the buy price, or at the open when it opened below it.
                var entry = bar.Open is { } open && open > 0 && open < buy ? open : buy;
                r.Status = RecommendationStatus.Entered;
                r.EnteredOn = bar.Date;
                r.EntryPrice = entry;
                r.AspiAtEntry = market.AspiOn(bar.Date);
                r.HoldUntil = isHold
                    ? bar.Date.AddYears(o.HoldYears)
                    : RecommendationRules.AddWeekdays(bar.Date, o.TradeMaxHoldSessions);

                // The order of the day's high and low isn't known: a trade that touches its stop on the day
                // it was bought counts as stopped (the cautious reading). The target isn't checked that day.
                if (!isHold && bar.Low <= stop)
                {
                    Close(r, bar.Date, stop, RecommendationStatus.HitStop, "Stopped out on the day it was bought", market, dividendsPerShare, o);
                    return;
                }
                continue;
            }

            if (r.Status != RecommendationStatus.Entered) return;

            // Stop first (cautious when a day touches both).
            if (!isHold && bar.Low <= stop)
            {
                var exit = bar.Open is { } open && open > 0 && open < stop ? open : stop;
                Close(r, bar.Date, exit, RecommendationStatus.HitStop, "Stop-loss hit", market, dividendsPerShare, o);
                return;
            }
            if (isHold && IsWeekEnd(bar.Date, market.Calendar) && bar.Close < stop)
            {
                Close(r, bar.Date, bar.Close, RecommendationStatus.HitStop, "Weekly close below the stop-loss", market, dividendsPerShare, o);
                return;
            }
            if (r.TargetPrice is { } target && bar.High >= target)
            {
                var exit = bar.Open is { } open && open > target ? open : target;
                Close(r, bar.Date, exit, RecommendationStatus.HitTarget, "Target reached", market, dividendsPerShare, o);
                return;
            }
            if (isHold && holdRuleBrokenOn is { } broken && bar.Date >= broken)
            {
                Close(r, bar.Date, bar.Close, RecommendationStatus.Expired, "Dividend cut: the hold's rule broke", market, dividendsPerShare, o);
                return;
            }
            if (r.HoldUntil is { } until && bar.Date >= until)
            {
                Close(r, bar.Date, bar.Close, RecommendationStatus.Expired, "Longest holding time reached", market, dividendsPerShare, o);
                return;
            }
        }

        // No bar after the buy-by date (the stock didn't trade): still missed once the market passed it.
        if (r.Status == RecommendationStatus.Waiting && r.BuyBy is { } by && lastSession > by)
            Miss(r, by);
    }

    /// <summary>
    /// Grades a holding review once <see cref="RecommendationOptions.ReviewGradeAfterSessions"/> sessions have
    /// passed: Hold and Add were right if the stock beat the ASPI; Trim and Sell were right if it didn't.
    /// </summary>
    public static void GradeReview(
        StockRecommendation r,
        IReadOnlyList<DayBar> barsAfter,
        MarketContext market,
        RecommendationOptions o)
    {
        if (r.Kind != RecommendationKind.HoldingReview || r.Status != RecommendationStatus.Waiting) return;

        var after = market.Calendar.Where(d => d > r.SessionDate).ToList();
        if (after.Count < o.ReviewGradeAfterSessions) return;
        var gradeDate = after[o.ReviewGradeAfterSessions - 1];

        var bar = barsAfter.LastOrDefault(b => b.Date <= gradeDate && b.Date > r.SessionDate);
        var close = bar?.Close ?? r.PriceAtCreate;
        var aspiThen = r.AspiAtCreate;
        var aspiNow = market.AspiOn(gradeDate);
        if (r.PriceAtCreate <= 0 || aspiThen is not > 0 || aspiNow is not > 0) return;

        var stockRet = (close / r.PriceAtCreate - 1) * 100m;
        var aspiRet = (aspiNow.Value / aspiThen.Value - 1) * 100m;
        var keep = r.Verdict is HoldingVerdict.Hold or HoldingVerdict.Add;

        r.Status = RecommendationStatus.Reviewed;
        r.ClosedOn = gradeDate;
        r.ExitPrice = close;
        r.AspiAtClose = aspiNow;
        r.NetReturnPercent = Math.Round(stockRet, 4);
        r.AspiReturnPercent = Math.Round(aspiRet, 4);
        r.BeatAspi = keep ? stockRet >= aspiRet : stockRet < aspiRet;
        r.CloseReason = string.Create(CultureInfo.InvariantCulture,
            $"After {o.ReviewGradeAfterSessions} sessions the stock moved {stockRet:0.0}% and the ASPI {aspiRet:0.0}%");
        r.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>Return so far on an open (entered) pick at <paramref name="price"/>, after fees.</summary>
    public static decimal? UnrealisedPercent(StockRecommendation r, decimal? price) =>
        r.Status == RecommendationStatus.Entered && r.EntryPrice is { } e && price is > 0
            ? RecommendationRules.NetReturnPercent(e, price.Value)
            : null;

    private static bool IsWeekEnd(DateOnly date, IReadOnlyList<DateOnly> calendar)
    {
        var week = ISOWeek.GetWeekOfYear(date.ToDateTime(TimeOnly.MinValue));
        for (var i = 0; i < calendar.Count; i++)
        {
            if (calendar[i] <= date) continue;
            return ISOWeek.GetWeekOfYear(calendar[i].ToDateTime(TimeOnly.MinValue)) != week;
        }
        return date.DayOfWeek == DayOfWeek.Friday;
    }

    private static void Reset(StockRecommendation r)
    {
        r.Status = RecommendationStatus.Waiting;
        r.EnteredOn = null;
        r.EntryPrice = null;
        r.AspiAtEntry = null;
        r.HoldUntil = null;
        r.ClosedOn = null;
        r.ExitPrice = null;
        r.AspiAtClose = null;
        r.CloseReason = null;
        r.DividendsReceived = null;
        r.NetReturnPercent = null;
        r.AspiReturnPercent = null;
        r.BeatAspi = null;
    }

    private static void Miss(StockRecommendation r, DateOnly buyBy)
    {
        r.Status = RecommendationStatus.Missed;
        r.ClosedOn = buyBy;
        r.CloseReason = "Buy price not reached in time";
        r.UpdatedAt = DateTime.UtcNow;
    }

    private static void Close(
        StockRecommendation r, DateOnly date, decimal exit, RecommendationStatus status, string reason,
        MarketContext market, Func<DateOnly, DateOnly, decimal> dividendsPerShare, RecommendationOptions o)
    {
        var entry = r.EntryPrice!.Value;
        var entered = r.EnteredOn!.Value;
        var dividends = Math.Round(dividendsPerShare(entered, date) * (1 - o.DividendTaxRate), 4);

        r.Status = status;
        r.ClosedOn = date;
        r.ExitPrice = exit;
        r.CloseReason = reason;
        r.DividendsReceived = dividends > 0 ? dividends : null;
        r.NetReturnPercent = RecommendationRules.NetReturnPercent(entry, exit, dividends);
        r.AspiAtClose = market.AspiOn(date);

        if (r.AspiAtEntry is > 0 && r.AspiAtClose is > 0)
        {
            var aspiRet = (r.AspiAtClose.Value / r.AspiAtEntry.Value - 1) * 100m;
            // The ASPI is a price index: long-term holds are also compared with the market's dividends.
            if (r.Kind == RecommendationKind.LongTermHold && market.DividendYield is > 0)
            {
                var years = (date.DayNumber - entered.DayNumber) / 365m;
                aspiRet += market.DividendYield.Value * years * (1 - o.DividendTaxRate);
            }
            r.AspiReturnPercent = Math.Round(aspiRet, 4);
            r.BeatAspi = r.NetReturnPercent > r.AspiReturnPercent;
        }
        r.UpdatedAt = DateTime.UtcNow;
    }
}
