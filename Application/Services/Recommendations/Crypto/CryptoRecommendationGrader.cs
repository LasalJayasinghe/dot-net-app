using dotnetApp.Domain.Entities;

namespace dotnetApp.Application.Services.Recommendations.Crypto;

/// <summary>
/// Grades saved crypto picks against later daily candles, with no database or network. Each call replays
/// the pick from the day after it was made, so running it again on the same candles gives the same answer.
/// Nothing here trades: it only records what would have happened.
/// </summary>
public static class CryptoRecommendationGrader
{
    /// <summary>
    /// Replays a pick over <paramref name="bars"/> (the coin's closed daily candles, oldest first; candles on
    /// or before <see cref="CryptoRecommendation.CandleDate"/> are skipped).
    /// </summary>
    /// <param name="btc">Bitcoin's closed daily candles, for the comparison. Ignored for Bitcoin's own picks.</param>
    /// <param name="lastClosedDay">The newest closed UTC day, to mark a pick Missed when the coin stopped trading.</param>
    public static void GradePick(
        CryptoRecommendation r,
        IReadOnlyList<CryptoBar> bars,
        IReadOnlyList<CryptoBar> btc,
        DateOnly lastClosedDay,
        CryptoRecommendationOptions o)
    {
        Reset(r);
        var compare = !string.Equals(r.Symbol, "BTC" + o.QuoteAsset, StringComparison.OrdinalIgnoreCase);

        foreach (var bar in bars)
        {
            if (bar.Date <= r.CandleDate) continue;

            if (r.Status == RecommendationStatus.Waiting)
            {
                if (bar.Date > r.BuyBy)
                {
                    Miss(r);
                    return;
                }
                if (bar.Low > r.BuyPrice) continue;

                // Filled at the buy price, or at the open when it opened below it.
                var entry = bar.Open > 0 && bar.Open < r.BuyPrice ? bar.Open : r.BuyPrice;
                r.Status = RecommendationStatus.Entered;
                r.EnteredOn = bar.Date;
                r.EntryPrice = entry;
                r.BtcAtEntry = compare ? CryptoRecommendationRules.CloseOn(btc, bar.Date) : null;
                r.HoldUntil = bar.Date.AddDays(o.MaxHoldDays);

                // The order of the day's high and low isn't known: touching the stop on the day it was
                // bought counts as stopped (the cautious reading). The target isn't checked that day.
                if (bar.Low <= r.StopLoss)
                {
                    Close(r, bar.Date, r.StopLoss, RecommendationStatus.HitStop, "Stopped out on the day it was bought", btc, compare, o);
                    return;
                }
                continue;
            }

            if (r.Status != RecommendationStatus.Entered) return;

            // Stop first (cautious when a day touches both).
            if (bar.Low <= r.StopLoss)
            {
                var exit = bar.Open > 0 && bar.Open < r.StopLoss ? bar.Open : r.StopLoss;
                Close(r, bar.Date, exit, RecommendationStatus.HitStop, "Stop-loss hit", btc, compare, o);
                return;
            }
            if (bar.High >= r.TargetPrice)
            {
                var exit = bar.Open > r.TargetPrice ? bar.Open : r.TargetPrice;
                Close(r, bar.Date, exit, RecommendationStatus.HitTarget, "Target reached", btc, compare, o);
                return;
            }
            if (r.HoldUntil is { } until && bar.Date >= until)
            {
                Close(r, bar.Date, bar.Close, RecommendationStatus.Expired, "Longest holding time reached", btc, compare, o);
                return;
            }
        }

        // No candle after the buy-by day (e.g. the pair was delisted): still missed once the day passed.
        if (r.Status == RecommendationStatus.Waiting && lastClosedDay > r.BuyBy)
            Miss(r);
    }

    /// <summary>Return so far on an entered pick at <paramref name="price"/>, after fees and slippage.</summary>
    public static decimal? UnrealisedPercent(CryptoRecommendation r, decimal? price, CryptoRecommendationOptions o) =>
        r.Status == RecommendationStatus.Entered && r.EntryPrice is { } e && price is > 0
            ? CryptoRecommendationRules.NetReturnPercent(e, price.Value, o)
            : null;

    private static void Reset(CryptoRecommendation r)
    {
        r.Status = RecommendationStatus.Waiting;
        r.EnteredOn = null;
        r.EntryPrice = null;
        r.BtcAtEntry = null;
        r.HoldUntil = null;
        r.ClosedOn = null;
        r.ExitPrice = null;
        r.BtcAtClose = null;
        r.CloseReason = null;
        r.NetReturnPercent = null;
        r.BtcReturnPercent = null;
        r.BeatBtc = null;
    }

    private static void Miss(CryptoRecommendation r)
    {
        r.Status = RecommendationStatus.Missed;
        r.ClosedOn = r.BuyBy;
        r.CloseReason = "Buy price not reached in time";
        r.UpdatedAt = DateTime.UtcNow;
    }

    private static void Close(
        CryptoRecommendation r, DateOnly date, decimal exit, RecommendationStatus status, string reason,
        IReadOnlyList<CryptoBar> btc, bool compare, CryptoRecommendationOptions o)
    {
        r.Status = status;
        r.ClosedOn = date;
        r.ExitPrice = exit;
        r.CloseReason = reason;
        r.NetReturnPercent = CryptoRecommendationRules.NetReturnPercent(r.EntryPrice!.Value, exit, o);

        if (compare)
        {
            r.BtcAtClose = CryptoRecommendationRules.CloseOn(btc, date);
            if (r.BtcAtEntry is > 0 && r.BtcAtClose is > 0)
            {
                var btcRet = (r.BtcAtClose.Value / r.BtcAtEntry.Value - 1) * 100m;
                r.BtcReturnPercent = Math.Round(btcRet, 4);
                r.BeatBtc = r.NetReturnPercent > r.BtcReturnPercent;
            }
        }
        r.UpdatedAt = DateTime.UtcNow;
    }
}
