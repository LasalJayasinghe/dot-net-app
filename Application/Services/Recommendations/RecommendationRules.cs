using dotnetApp.Application.Trading.Indicators;
using dotnetApp.Domain.Common;
using dotnetApp.Domain.Entities;

namespace dotnetApp.Application.Services.Recommendations;

/// <summary>One stored CSE session for one stock.</summary>
public sealed record DayBar(DateOnly Date, decimal? Open, decimal High, decimal Low, decimal Close, long Volume, decimal? Turnover);

/// <summary>Report figures for one stock. "Trusted" = Verified or Manual in <c>CseFinancialReports</c>.</summary>
public sealed record StockFundamentals(
    decimal? Nav, bool NavTrusted,
    decimal? EpsTtm, bool EpsTrusted,
    decimal? DebtToEquity, bool LeverageTrusted);

/// <summary>
/// Dividends per share by 12-month period, newest first: [0] = the last 12 months, [1] = 12–24 months ago…
/// <see cref="Covered"/> says how many periods the stored history fully covers.
/// </summary>
public sealed record DividendRecord(IReadOnlyList<decimal> DpsByYear, int Covered)
{
    public decimal Last12Months => DpsByYear.Count > 0 ? DpsByYear[0] : 0m;
}

/// <summary>Market-wide facts for the session.</summary>
public sealed record MarketContext(
    decimal? Per, decimal? Pbv, decimal? DividendYield,
    bool AspiBelowSma50,
    IReadOnlyList<DateOnly> Calendar,
    IReadOnlyDictionary<DateOnly, decimal> Aspi)
{
    /// <summary>ASPI close on the date, or the last close before it.</summary>
    public decimal? AspiOn(DateOnly date)
    {
        if (Aspi.TryGetValue(date, out var v)) return v;
        for (var i = Calendar.Count - 1; i >= 0; i--)
            if (Calendar[i] <= date && Aspi.TryGetValue(Calendar[i], out var w)) return w;
        return null;
    }
}

/// <summary>Why a pick was made (or why a score is low). Saved with the pick and used by the scoreboard.</summary>
public sealed record Reason(string Code, string Text, decimal? Value = null);

/// <summary>Everything the rules worked out about one stock on one session.</summary>
public sealed class StockAnalysis
{
    public string Symbol { get; init; } = "";
    public DateOnly Date { get; init; }
    public decimal Close { get; init; }
    public decimal Atr { get; init; }
    public decimal Sma20 { get; init; }
    public decimal Sma50 { get; init; }
    public decimal Rsi { get; init; }
    public decimal Return3m { get; init; }
    public decimal? AspiReturn3m { get; init; }
    public decimal SwingLow20 { get; init; }
    public decimal High60 { get; init; }
    public decimal TradedDaysPercent { get; init; }
    public decimal MedianTurnover { get; init; }
    public decimal AverageTurnover { get; init; }
    public bool Liquid { get; init; }
    public bool PossibleCorporateAction { get; init; }
    public decimal? Pe { get; init; }
    public decimal? Pbv { get; init; }
    public decimal? DividendYield { get; init; }
    public decimal? Roe { get; init; }
    public decimal? FairValue { get; init; }
    public decimal ValueScore { get; init; }
    public decimal TrendScore { get; init; }
    public decimal RiskScore { get; init; }
    public int Score { get; init; }
    public List<Reason> Reasons { get; init; } = new();

    /// <summary>Suggested position size in LKR: a small share of average daily turnover.</summary>
    public decimal MaxPositionLkr(RecommendationOptions o) =>
        Math.Round(AverageTurnover * o.MaxPositionPercentOfTurnover / 100m, 0);
}

/// <summary>Prices for a trade or a long-term hold.</summary>
public sealed record PickPlan(decimal BuyPrice, decimal StopLoss, decimal? TargetPrice, decimal? NetGainAtTarget, decimal NetLossAtStop, List<Reason> Reasons);

/// <summary>A verdict on a stock already held.</summary>
public sealed record ReviewPlan(HoldingVerdict Verdict, decimal? TargetPrice, decimal StopLoss, List<Reason> Reasons);

/// <summary>
/// The recommendation rules, with no database: indicators, the 0–100 score, the liquidity filter, the
/// price rules for trades and long-term holds, and the holding-review verdict. See Docs/recommendations.md.
/// </summary>
public static class RecommendationRules
{
    /// <summary>Fewest stored sessions needed to analyse a stock (3-month return + warm-up).</summary>
    public const int MinBars = 64;

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Return after the 1.12% CSE fee on each side, plus any dividends per share, in %.</summary>
    public static decimal NetReturnPercent(decimal buy, decimal sell, decimal dividends = 0m)
    {
        var cost = buy * (1 + CseFees.BuyRate);
        if (cost <= 0) return 0m;
        var proceeds = sell * (1 - CseFees.SellRate) + dividends;
        return Math.Round((proceeds - cost) / cost * 100m, 4);
    }

    public static decimal RoundDown(decimal price, decimal step) =>
        step <= 0 ? price : Math.Floor(price / step) * step;

    /// <summary>Adds weekdays (CSE holidays aren't known ahead, so this is approximate).</summary>
    public static DateOnly AddWeekdays(DateOnly date, int days)
    {
        var d = date;
        var added = 0;
        while (added < days)
        {
            d = d.AddDays(1);
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) added++;
        }
        return d;
    }

    private static decimal Clamp01(decimal v) => v < 0 ? 0 : v > 1 ? 1 : v;

    private static decimal Median(List<decimal> values)
    {
        if (values.Count == 0) return 0m;
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2m;
    }

    private static string Money(decimal v) => v.ToString("#,0.##", System.Globalization.CultureInfo.InvariantCulture);

    // ── Analysis and score ───────────────────────────────────────────────────

    /// <summary>
    /// Works out indicators, valuation and the score from stored daily bars (oldest first). Null when
    /// there are fewer than <see cref="MinBars"/> sessions.
    /// </summary>
    public static StockAnalysis? Analyze(
        string symbol,
        IReadOnlyList<DayBar> bars,
        StockFundamentals? f,
        DividendRecord? dividends,
        MarketContext market,
        RecommendationOptions o)
    {
        if (bars.Count < MinBars) return null;

        var sma20 = new Sma(20);
        var sma50 = new Sma(50);
        var rsi = new Rsi(14);
        var atr = new Atr(14);
        var corporateAction = false;
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            sma20.Update(b.Close);
            sma50.Update(b.Close);
            rsi.Update(b.Close);
            atr.Update(b.High, b.Low, b.Close);
            if (i > 0 && bars[i - 1].Close > 0)
            {
                var move = Math.Abs(b.Close / bars[i - 1].Close - 1) * 100m;
                if (move > o.CorporateActionMovePercent) corporateAction = true;
            }
        }

        var last = bars[^1];
        var close = last.Close;
        var reasons = new List<Reason>();

        // Liquidity over the last N market sessions.
        var window = market.Calendar.Count > 0
            ? market.Calendar.Skip(Math.Max(0, market.Calendar.Count - o.LiquidityWindowSessions)).ToHashSet()
            : bars.Skip(Math.Max(0, bars.Count - o.LiquidityWindowSessions)).Select(b => b.Date).ToHashSet();
        var inWindow = bars.Where(b => window.Contains(b.Date)).ToList();
        var tradedPct = window.Count == 0 ? 0m : Math.Round(inWindow.Count * 100m / window.Count, 1);
        var turnovers = inWindow.Select(b => b.Turnover is > 0 ? b.Turnover.Value : b.Close * b.Volume).ToList();
        var avgTurnover = turnovers.Count == 0 ? 0m : turnovers.Average();
        // Days without a trade count as zero turnover in the median.
        var padded = turnovers.Concat(Enumerable.Repeat(0m, Math.Max(0, window.Count - turnovers.Count))).ToList();
        var medianTurnover = Median(padded);
        var liquid = tradedPct >= o.MinTradedDaysPercent && medianTurnover >= o.MinMedianTurnoverLkr;
        if (!liquid)
            reasons.Add(new Reason("illiquid",
                $"Thinly traded: traded on {tradedPct:0}% of the last {window.Count} sessions, median turnover LKR {Money(medianTurnover)}",
                medianTurnover));
        if (corporateAction)
            reasons.Add(new Reason("corporate-action",
                $"A one-day move over {o.CorporateActionMovePercent:0}% (possible split, bonus or rights issue; prices aren't adjusted)"));

        // Swing low, resistance, 3-month return.
        var swingLow = bars.Skip(Math.Max(0, bars.Count - 20)).Min(b => b.Low);
        var high60 = bars.Skip(Math.Max(0, bars.Count - 60)).Max(b => b.High);
        var past = bars[^64];
        var ret3m = past.Close > 0 ? (close / past.Close - 1) * 100m : 0m;
        var aspiNow = market.AspiOn(last.Date);
        var aspiPast = market.AspiOn(past.Date);
        decimal? aspiRet = aspiNow is > 0 && aspiPast is > 0 ? (aspiNow.Value / aspiPast.Value - 1) * 100m : null;

        // Valuation.
        decimal? pe = f is { EpsTrusted: true, EpsTtm: > 0 } ? close / f.EpsTtm!.Value : null;
        decimal? pbv = f is { NavTrusted: true, Nav: > 0 } ? close / f.Nav!.Value : null;
        decimal? roe = f is { EpsTrusted: true, NavTrusted: true, Nav: > 0, EpsTtm: not null } ? f.EpsTtm!.Value / f.Nav!.Value * 100m : null;
        decimal? yield = dividends != null && close > 0 ? dividends.Last12Months / close * 100m : null;

        var fairParts = new List<decimal>();
        if (f is { EpsTrusted: true, EpsTtm: > 0 } && market.Per is > 0) fairParts.Add(f.EpsTtm!.Value * market.Per.Value);
        if (f is { NavTrusted: true, Nav: > 0 } && market.Pbv is > 0) fairParts.Add(f.Nav!.Value * market.Pbv.Value);
        decimal? fair = fairParts.Count > 0 ? fairParts.Average() : null;

        // Value score (0–40).
        decimal value = 0;
        if (pe is { } peV && market.Per is > 0)
        {
            var ratio = peV / market.Per.Value;
            value += Clamp01((1.5m - ratio) / 1.0m) * 15m;
            if (ratio < 0.8m) reasons.Add(new Reason("pe-below-market", $"P/E {peV:0.0} against the market's {market.Per.Value:0.0}", Math.Round(peV, 2)));
            else if (ratio > 1.5m) reasons.Add(new Reason("pe-above-market", $"P/E {peV:0.0} is well above the market's {market.Per.Value:0.0}", Math.Round(peV, 2)));
        }
        else if (f == null || !f.EpsTrusted)
        {
            reasons.Add(new Reason("no-verified-eps", "No verified earnings figures yet"));
        }
        if (pbv is { } pbvV && market.Pbv is > 0)
        {
            var ratio = pbvV / market.Pbv.Value;
            value += Clamp01((1.5m - ratio) / 1.0m) * 10m;
            if (ratio < 0.8m) reasons.Add(new Reason("pbv-below-market", $"P/BV {pbvV:0.00} against the market's {market.Pbv.Value:0.00}", Math.Round(pbvV, 2)));
        }
        if (yield is { } y && y > 0)
        {
            var bench = market.DividendYield is > 0 ? market.DividendYield.Value * 2m : 10m;
            value += Clamp01(y / bench) * 8m;
            if (market.DividendYield is > 0 && y >= market.DividendYield.Value)
                reasons.Add(new Reason("yield-above-market", $"Dividend yield {y:0.0}% against the market's {market.DividendYield.Value:0.0}%", Math.Round(y, 2)));
        }
        if (roe is { } r)
        {
            value += Clamp01(r / 20m) * 4m;
            if (r >= 15m) reasons.Add(new Reason("high-roe", $"Return on equity {r:0}%", Math.Round(r, 1)));
        }
        if (f is { LeverageTrusted: true })
        {
            var de = f.DebtToEquity ?? 0m;
            value += de <= 0.5m ? 3m : de <= 1m ? 1.5m : 0m;
            if (de > 2m) reasons.Add(new Reason("high-debt", $"Debt is {de:0.0} times equity", Math.Round(de, 2)));
        }

        // Trend score (0–40).
        decimal trend = 0;
        if (close > sma50.Value) { trend += 10; reasons.Add(new Reason("above-sma50", "Above its 50-day average", Math.Round(sma50.Value, 2))); }
        else reasons.Add(new Reason("below-sma50", "Below its 50-day average", Math.Round(sma50.Value, 2)));
        if (sma20.Value > sma50.Value) trend += 8;
        if (aspiRet is { } ar)
        {
            var rel = ret3m - ar;
            trend += Clamp01((rel + 10m) / 20m) * 12m;
            if (rel > 5m) reasons.Add(new Reason("beats-aspi-3m", $"Up {rel:0.0}% more than the ASPI over 3 months", Math.Round(rel, 2)));
            else if (rel < -10m) reasons.Add(new Reason("lags-aspi-3m", $"{-rel:0.0}% behind the ASPI over 3 months", Math.Round(rel, 2)));
        }
        var rsiV = rsi.Value;
        if (rsiV is >= 40 and <= 65) trend += 10;
        else if (rsiV is >= 30 and < 40 or > 65 and <= 70) trend += 5;
        if (rsiV > 70) reasons.Add(new Reason("overbought", $"RSI {rsiV:0}: overbought", Math.Round(rsiV, 1)));

        // Risk score (0–20).
        decimal risk = 0;
        var atrPct = close > 0 ? atr.Value / close * 100m : 100m;
        risk += atrPct < 2m ? 10 : atrPct < 4m ? 6 : 2;
        risk += medianTurnover >= o.MinMedianTurnoverLkr * 5 ? 10 : medianTurnover >= o.MinMedianTurnoverLkr * 2 ? 6 : 3;
        if (atrPct >= 4m) reasons.Add(new Reason("volatile", $"Moves about {atrPct:0.0}% a day on average", Math.Round(atrPct, 2)));

        var score = (int)Math.Round(Math.Clamp(value + trend + risk, 0, 100));

        return new StockAnalysis
        {
            Symbol = symbol,
            Date = last.Date,
            Close = close,
            Atr = atr.Value,
            Sma20 = sma20.Value,
            Sma50 = sma50.Value,
            Rsi = rsiV,
            Return3m = Math.Round(ret3m, 2),
            AspiReturn3m = aspiRet is { } a ? Math.Round(a, 2) : null,
            SwingLow20 = swingLow,
            High60 = high60,
            TradedDaysPercent = tradedPct,
            MedianTurnover = Math.Round(medianTurnover, 0),
            AverageTurnover = Math.Round(avgTurnover, 0),
            Liquid = liquid,
            PossibleCorporateAction = corporateAction,
            Pe = pe is { } p1 ? Math.Round(p1, 2) : null,
            Pbv = pbv is { } p2 ? Math.Round(p2, 2) : null,
            DividendYield = yield is { } p3 ? Math.Round(p3, 2) : null,
            Roe = roe is { } p4 ? Math.Round(p4, 1) : null,
            FairValue = fair is { } p5 ? Math.Round(p5, 2) : null,
            ValueScore = Math.Round(value, 1),
            TrendScore = Math.Round(trend, 1),
            RiskScore = Math.Round(risk, 1),
            Score = score,
            Reasons = reasons,
        };
    }

    public static string Confidence(int score) => score >= 75 ? "High" : score >= 60 ? "Medium" : "Low";

    // ── Short-term trade ─────────────────────────────────────────────────────

    /// <summary>
    /// A trade pick, or null with the reason it failed. Buy near support, stop 2 × ATR below (capped),
    /// target at resistance or fair value but at most 3 × the risk; it must clear the fees and the
    /// minimum net gain and pay at least <see cref="RecommendationOptions.MinRewardToRisk"/> × the risk.
    /// </summary>
    public static PickPlan? BuildTrade(StockAnalysis a, bool weakMarket, RecommendationOptions o, out string? whyNot)
    {
        whyNot = null;
        if (!a.Liquid) { whyNot = "illiquid"; return null; }
        if (a.PossibleCorporateAction) { whyNot = "possible corporate action"; return null; }
        if (a.Score < o.MinScoreForTrade) { whyNot = $"score {a.Score} below {o.MinScoreForTrade}"; return null; }
        if (a.Close <= a.Sma50) { whyNot = "below the 50-day average"; return null; }
        if (a.Rsi > 70) { whyNot = "overbought"; return null; }
        if (a.Atr <= 0) { whyNot = "no price range"; return null; }

        var buy = Math.Max(a.SwingLow20, a.Close - a.Atr);
        if (weakMarket) buy -= a.Atr * 0.5m;
        buy = RoundDown(Math.Min(buy, a.Close), o.PriceStep);
        if (buy <= 0) { whyNot = "no buy price"; return null; }

        var stop = RoundDown(Math.Max(buy - 2m * a.Atr, buy * (1 - o.MaxStopTradePercent / 100m)), o.PriceStep);
        if (stop >= buy) stop = RoundDown(buy - o.PriceStep, o.PriceStep);
        var risk = buy - stop;
        if (risk <= 0 || stop <= 0) { whyNot = "no room for a stop"; return null; }

        var resistance = Math.Max(a.High60, a.FairValue ?? 0m);
        var target = RoundDown(Math.Min(resistance, buy + 3m * risk), o.PriceStep);
        if (target - buy < o.MinRewardToRisk * risk) { whyNot = "target too close for the risk"; return null; }

        var gain = NetReturnPercent(buy, target);
        if (gain < o.MinNetGainPercent) { whyNot = $"net gain {gain:0.0}% after fees below {o.MinNetGainPercent:0.0}%"; return null; }

        var reasons = new List<Reason>
        {
            new("buy-near-support", $"Buy near support at {buy:0.00} (recent low {a.SwingLow20:0.00})", buy),
            new("target", $"Target {target:0.00}: {gain:0.0}% after fees", target),
        };
        if (weakMarket) reasons.Add(new Reason("weak-market", "ASPI is below its 50-day average, so the buy price is set lower"));
        return new PickPlan(buy, stop, target, gain, NetReturnPercent(buy, stop), reasons);
    }

    // ── Long-term hold (3 to 5 years) ────────────────────────────────────────

    /// <summary>
    /// A long-term hold pick, or null with the reason. Only for liquid stocks with a dividend yield of at
    /// least the market's and the minimum, paid each year with no cut and covered by earnings, with
    /// modest debt and a valuation not far above the market.
    /// </summary>
    public static PickPlan? BuildLongTermHold(
        StockAnalysis a, StockFundamentals? f, DividendRecord? d, MarketContext market,
        RecommendationOptions o, out string? whyNot)
    {
        whyNot = null;
        if (!a.Liquid) { whyNot = "illiquid"; return null; }
        if (a.PossibleCorporateAction) { whyNot = "possible corporate action"; return null; }
        if (d == null || a.DividendYield is not { } y) { whyNot = "no dividend record"; return null; }

        var minYield = Math.Max(o.MinDividendYieldPercent, market.DividendYield ?? 0m);
        if (y < minYield) { whyNot = $"yield {y:0.0}% below {minYield:0.0}%"; return null; }

        if (d.Covered < o.MinDividendYears || d.DpsByYear.Count < o.MinDividendYears)
        { whyNot = $"dividend history covers {d.Covered} of {o.MinDividendYears} years"; return null; }
        for (var i = 0; i < o.MinDividendYears; i++)
            if (d.DpsByYear[i] <= 0) { whyNot = "a year without dividends"; return null; }
        if (d.DpsByYear.Count > 1 && d.DpsByYear[0] < d.DpsByYear[1] * 0.95m) { whyNot = "dividend was cut"; return null; }

        if (f is not { EpsTrusted: true, EpsTtm: > 0 }) { whyNot = "earnings not verified"; return null; }
        if (d.Last12Months > f.EpsTtm!.Value) { whyNot = "dividend not covered by earnings"; return null; }
        if (!f.LeverageTrusted) { whyNot = "debt not verified"; return null; }
        if ((f.DebtToEquity ?? 0m) > o.MaxDebtToEquity) { whyNot = "debt too high"; return null; }
        if (a.Pe is { } pe && market.Per is > 0 && pe > market.Per.Value * o.MaxValuationToMarket) { whyNot = "P/E too high"; return null; }
        if (a.Pbv is { } pbv && market.Pbv is > 0 && pbv > market.Pbv.Value * o.MaxValuationToMarket) { whyNot = "P/BV too high"; return null; }

        var buy = RoundDown(Math.Min(Math.Max(a.SwingLow20, a.Close - a.Atr), a.Close), o.PriceStep);
        if (buy <= 0) { whyNot = "no buy price"; return null; }
        var stop = RoundDown(buy * (1 - o.MaxStopHoldPercent / 100m), o.PriceStep);

        decimal? target = null;
        decimal? gain = null;
        if (a.FairValue is { } fv)
        {
            var t = RoundDown(fv, o.PriceStep);
            var g = NetReturnPercent(buy, t);
            if (g >= o.MinNetGainPercent) { target = t; gain = g; }
        }

        var reasons = new List<Reason>
        {
            new("dividend-yield", $"Dividend yield {y:0.0}% (at least {minYield:0.0}% needed)", y),
            new("steady-dividend", $"Dividends paid in each of the last {o.MinDividendYears} years with no cut"),
            new("dividend-covered", $"Dividend Rs {d.Last12Months:0.##} is covered by earnings of Rs {f.EpsTtm.Value:0.##} a share"),
        };
        reasons.Add(target is { } tt
            ? new Reason("fair-value", $"Fair value about {tt:0.00} from the market's P/E and P/BV", tt)
            : new Reason("income-hold", "Priced near fair value: held for the dividends, no price target"));
        return new PickPlan(buy, stop, target, gain, NetReturnPercent(buy, stop), reasons);
    }

    // ── Holding review ───────────────────────────────────────────────────────

    /// <summary>Hold, Add, Trim or Sell for a stock already held, with a target above the break-even price and a stop.</summary>
    public static ReviewPlan ReviewHolding(StockAnalysis a, decimal averageBuyPrice, RecommendationOptions o)
    {
        var reasons = new List<Reason>();
        var bes = averageBuyPrice > 0 ? CseFees.BreakEvenPrice(averageBuyPrice) : 0m;
        var stop = RoundDown(Math.Max(a.Close - 2m * a.Atr, a.Close * (1 - o.MaxStopTradePercent / 100m)), o.PriceStep);
        var targetRaw = Math.Max(Math.Max(a.High60, a.FairValue ?? 0m), bes * (1 + o.MinNetGainPercent / 100m));
        var target = RoundDown(targetRaw, o.PriceStep);
        if (bes > 0) reasons.Add(new Reason("break-even", $"Break-even sell price after fees {bes:0.00}", Math.Round(bes, 2)));

        var rel = a.AspiReturn3m is { } ar ? a.Return3m - ar : 0m;
        HoldingVerdict verdict;
        if (a.PossibleCorporateAction)
        {
            verdict = HoldingVerdict.Hold;
            reasons.Add(new Reason("check-corporate-action", "Price history has a jump that looks like a split or bonus issue; check before acting"));
        }
        else if (a.Score < 35 || (a.Close < a.Sma50 && rel < -10m))
        {
            verdict = HoldingVerdict.Sell;
            reasons.Add(new Reason("weak", a.Score < 35 ? $"Low score ({a.Score})" : "Below its 50-day average and lagging the ASPI"));
        }
        else if ((a.Close >= a.High60 * 0.98m && a.Rsi >= 70) || (a.FairValue is > 0 && a.Close >= a.FairValue.Value * 1.3m))
        {
            verdict = HoldingVerdict.Trim;
            reasons.Add(new Reason("stretched", a.Rsi >= 70 ? "Near its 60-day high and overbought" : "Well above fair value"));
        }
        else if (a.Score >= o.MinScoreForTrade && a.Close > a.Sma50 && a.Rsi < 60)
        {
            verdict = HoldingVerdict.Add;
            reasons.Add(new Reason("strong", $"High score ({a.Score}) and an intact trend"));
        }
        else
        {
            verdict = HoldingVerdict.Hold;
            reasons.Add(new Reason("intact", "No strong reason to change the position"));
        }

        reasons.AddRange(a.Reasons.Where(r => r.Code is not "illiquid"));
        return new ReviewPlan(verdict, target, stop, reasons);
    }
}
