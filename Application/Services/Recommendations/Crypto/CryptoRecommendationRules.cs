using System.Globalization;
using dotnetApp.Application.Trading.Indicators;

namespace dotnetApp.Application.Services.Recommendations.Crypto;

/// <summary>One closed Binance daily candle (UTC day). <see cref="QuoteVolume"/> is the traded value in USDT.</summary>
public sealed record CryptoBar(DateOnly Date, decimal Open, decimal High, decimal Low, decimal Close, decimal QuoteVolume);

/// <summary>Everything the rules worked out about one coin on one day.</summary>
public sealed class CryptoAnalysis
{
    public string Symbol { get; init; } = "";
    public DateOnly Date { get; init; }
    public decimal Close { get; init; }
    public decimal Atr { get; init; }
    public decimal AtrPercent { get; init; }
    public decimal Sma20 { get; init; }
    public decimal Sma50 { get; init; }
    public decimal Sma100 { get; init; }
    public decimal Rsi { get; init; }
    public decimal Return30d { get; init; }
    public decimal? BtcReturn30d { get; init; }
    public decimal SwingLow20 { get; init; }
    public decimal High60 { get; init; }
    public decimal MedianQuoteVolume { get; init; }
    public decimal VolumeTrend { get; init; }
    public bool Liquid { get; init; }
    public bool RecentPump { get; init; }
    public decimal TrendScore { get; init; }
    public decimal MomentumScore { get; init; }
    public decimal RiskScore { get; init; }
    public int Score { get; init; }
    public List<Reason> Reasons { get; init; } = new();

    /// <summary>Suggested largest position in USDT: a small share of median daily traded value.</summary>
    public decimal MaxPositionUsd(CryptoRecommendationOptions o) =>
        Math.Round(MedianQuoteVolume * o.MaxPositionPercentOfVolume / 100m, 0);
}

/// <summary>Prices for a crypto pick.</summary>
public sealed record CryptoPickPlan(decimal BuyPrice, decimal StopLoss, decimal TargetPrice, decimal NetGainAtTarget, decimal NetLossAtStop, List<Reason> Reasons);

/// <summary>
/// The crypto recommendation rules, with no database or network: indicators, the 0–100 score, the
/// liquidity filter and the trade prices. Same idea as the CSE rules (<see cref="RecommendationRules"/>),
/// with no company figures or dividends, Binance's costs, and Bitcoin as the market. See
/// Docs/crypto-recommendations.md.
/// </summary>
public static class CryptoRecommendationRules
{
    /// <summary>Fewest daily candles the indicators need (100-day average + warm-up).</summary>
    public const int MinBars = 105;

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Cost on each side as a fraction: fee + slippage.</summary>
    public static decimal SideCost(CryptoRecommendationOptions o) => (o.FeePercentPerSide + o.SlippagePercentPerSide) / 100m;

    /// <summary>Return after fees and slippage on both sides, in %.</summary>
    public static decimal NetReturnPercent(decimal buy, decimal sell, CryptoRecommendationOptions o)
    {
        var side = SideCost(o);
        var cost = buy * (1 + side);
        if (cost <= 0) return 0m;
        var proceeds = sell * (1 - side);
        return Math.Round((proceeds - cost) / cost * 100m, 4);
    }

    /// <summary>Rounds down to the pair's price step (tick size). No step: 8 significant digits.</summary>
    public static decimal RoundDown(decimal price, decimal tickSize)
    {
        if (price <= 0) return 0m;
        if (tickSize > 0) return Math.Floor(price / tickSize) * tickSize;
        var digits = Math.Max(0, 7 - (int)Math.Floor(Math.Log10((double)price)));
        var scale = (decimal)Math.Pow(10, Math.Min(digits, 20));
        return Math.Floor(price * scale) / scale;
    }

    private static decimal Clamp01(decimal v) => v < 0 ? 0 : v > 1 ? 1 : v;

    private static decimal Median(IEnumerable<decimal> source)
    {
        var values = source.OrderBy(v => v).ToList();
        if (values.Count == 0) return 0m;
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2m;
    }

    /// <summary>Prices for display: enough digits for small coins.</summary>
    public static string Price(decimal v)
    {
        var digits = v >= 1000 ? 2 : v >= 1 ? 4 : v >= 0.01m ? 6 : 10;
        return Math.Round(v, digits).ToString("0.##########", CultureInfo.InvariantCulture);
    }

    private static string Usd(decimal v) =>
        v >= 1_000_000m
            ? (v / 1_000_000m).ToString("0.#", CultureInfo.InvariantCulture) + "M"
            : v.ToString("#,0", CultureInfo.InvariantCulture);

    public static string Confidence(int score) => score >= 75 ? "High" : score >= 60 ? "Medium" : "Low";

    /// <summary>Bitcoin's close on the day, or the last close before it.</summary>
    public static decimal? CloseOn(IReadOnlyList<CryptoBar> bars, DateOnly date)
    {
        for (var i = bars.Count - 1; i >= 0; i--)
            if (bars[i].Date <= date) return bars[i].Close;
        return null;
    }

    /// <summary>True when Bitcoin's last close is below its 50-day average: fewer picks, lower buy prices.</summary>
    public static bool WeakMarket(IReadOnlyList<CryptoBar> btc)
    {
        if (btc.Count < 50) return false;
        return btc[^1].Close < btc.Skip(btc.Count - 50).Average(b => b.Close);
    }

    // ── Analysis and score ───────────────────────────────────────────────────

    /// <summary>
    /// Works out indicators and the score from closed daily candles (oldest first). Null when there are
    /// fewer than <see cref="MinBars"/> candles or <see cref="CryptoRecommendationOptions.MinHistoryDays"/>.
    /// </summary>
    public static CryptoAnalysis? Analyze(string symbol, IReadOnlyList<CryptoBar> bars, IReadOnlyList<CryptoBar> btc, CryptoRecommendationOptions o)
    {
        if (bars.Count < Math.Max(MinBars, o.MinHistoryDays)) return null;

        var sma20 = new Sma(20);
        var sma50 = new Sma(50);
        var sma100 = new Sma(100);
        var rsi = new Rsi(14);
        var atr = new Atr(14);
        foreach (var b in bars)
        {
            sma20.Update(b.Close);
            sma50.Update(b.Close);
            sma100.Update(b.Close);
            rsi.Update(b.Close);
            atr.Update(b.High, b.Low, b.Close);
        }

        var last = bars[^1];
        var close = last.Close;
        var reasons = new List<Reason>();

        // Liquidity: median traded value over the window (a day with no trades counts as 0).
        var window = bars.Skip(Math.Max(0, bars.Count - o.LiquidityWindowDays)).ToList();
        var median = Median(window.Select(b => b.QuoteVolume));
        var liquid = median >= o.MinMedianQuoteVolume;
        if (!liquid)
            reasons.Add(new Reason("illiquid", $"Thinly traded: median ${Usd(median)} a day over {window.Count} days", Math.Round(median, 0)));

        // A pump or crash in the last two weeks: candles after it say little about the next weeks.
        var pump = false;
        var lookStart = Math.Max(1, bars.Count - o.PumpLookbackDays);
        for (var i = lookStart; i < bars.Count; i++)
        {
            if (bars[i - 1].Close <= 0) continue;
            if (Math.Abs(bars[i].Close / bars[i - 1].Close - 1) * 100m > o.PumpMovePercent) pump = true;
        }
        if (pump)
            reasons.Add(new Reason("recent-pump", $"A one-day move over {o.PumpMovePercent:0}% in the last {o.PumpLookbackDays} days"));

        var swingLow = bars.Skip(Math.Max(0, bars.Count - 20)).Min(b => b.Low);
        var high60 = bars.Skip(Math.Max(0, bars.Count - 60)).Max(b => b.High);
        var past = bars[^31];
        var ret30 = past.Close > 0 ? (close / past.Close - 1) * 100m : 0m;
        var btcNow = CloseOn(btc, last.Date);
        var btcPast = CloseOn(btc, past.Date);
        decimal? btcRet = btcNow is > 0 && btcPast is > 0 ? (btcNow.Value / btcPast.Value - 1) * 100m : null;
        var isBtc = string.Equals(symbol, "BTC" + o.QuoteAsset, StringComparison.OrdinalIgnoreCase);

        var vol7 = bars.Skip(bars.Count - 7).Average(b => b.QuoteVolume);
        var vol30 = window.Count == 0 ? 0m : window.Average(b => b.QuoteVolume);
        var volTrend = vol30 > 0 ? vol7 / vol30 : 1m;

        // Trend (0–50).
        decimal trend = 0;
        if (close > sma50.Value) { trend += 12; reasons.Add(new Reason("above-sma50", "Above its 50-day average", sma50.Value)); }
        else reasons.Add(new Reason("below-sma50", "Below its 50-day average", sma50.Value));
        if (sma20.Value > sma50.Value) trend += 8;
        if (close > sma100.Value) { trend += 8; reasons.Add(new Reason("above-sma100", "Above its 100-day average", sma100.Value)); }
        if (btcRet is { } br && !isBtc)
        {
            var rel = ret30 - br;
            trend += Clamp01((rel + 15m) / 30m) * 12m;
            if (rel > 10m) reasons.Add(new Reason("beats-btc-30d", $"Up {rel:0.0}% more than Bitcoin over 30 days", Math.Round(rel, 2)));
            else if (rel < -15m) reasons.Add(new Reason("lags-btc-30d", $"{-rel:0.0}% behind Bitcoin over 30 days", Math.Round(rel, 2)));
        }
        else
        {
            trend += Clamp01((ret30 + 15m) / 30m) * 12m;
        }
        var rsiV = rsi.Value;
        if (rsiV is >= 45 and <= 65) trend += 10;
        else if (rsiV is >= 35 and < 45 or > 65 and <= 72) trend += 5;
        if (rsiV > 72) reasons.Add(new Reason("overbought", $"RSI {rsiV:0}: overbought", Math.Round(rsiV, 1)));

        // Momentum (0–20): rising interest without a blow-off.
        decimal momentum = Clamp01((volTrend - 0.8m) / 0.8m) * 10m;
        if (volTrend >= 1.3m) reasons.Add(new Reason("volume-rising", $"Trading {volTrend:0.0}× its 30-day average this week", Math.Round(volTrend, 2)));
        momentum += ret30 is >= 0 and <= 60 ? 10 : ret30 is > 60 and <= 100 ? 5 : 0;
        if (ret30 > 100) reasons.Add(new Reason("stretched", $"Up {ret30:0}% in 30 days", Math.Round(ret30, 1)));

        // Risk (0–30): calmer and busier coins score higher.
        var atrPct = close > 0 ? atr.Value / close * 100m : 100m;
        decimal risk = atrPct < 4m ? 15 : atrPct < 7m ? 10 : atrPct < 10m ? 5 : 0;
        risk += median >= o.MinMedianQuoteVolume * 10 ? 15 : median >= o.MinMedianQuoteVolume * 3 ? 10 : 5;
        if (atrPct >= 7m) reasons.Add(new Reason("volatile", $"Moves about {atrPct:0.0}% a day on average", Math.Round(atrPct, 2)));

        var score = (int)Math.Round(Math.Clamp(trend + momentum + risk, 0, 100));

        return new CryptoAnalysis
        {
            Symbol = symbol,
            Date = last.Date,
            Close = close,
            Atr = atr.Value,
            AtrPercent = Math.Round(atrPct, 2),
            Sma20 = sma20.Value,
            Sma50 = sma50.Value,
            Sma100 = sma100.Value,
            Rsi = Math.Round(rsiV, 1),
            Return30d = Math.Round(ret30, 2),
            BtcReturn30d = btcRet is { } x ? Math.Round(x, 2) : null,
            SwingLow20 = swingLow,
            High60 = high60,
            MedianQuoteVolume = Math.Round(median, 2),
            VolumeTrend = Math.Round(volTrend, 2),
            Liquid = liquid,
            RecentPump = pump,
            TrendScore = Math.Round(trend, 1),
            MomentumScore = Math.Round(momentum, 1),
            RiskScore = Math.Round(risk, 1),
            Score = score,
            Reasons = reasons,
        };
    }

    // ── Trade prices ─────────────────────────────────────────────────────────

    /// <summary>
    /// A pick, or null with the reason it failed. Buy near support (the 20-day low or close − 1 ATR, half
    /// an ATR lower when Bitcoin is weak), stop 2 ATR below (capped), target at the 60-day high but at most
    /// 3 × the risk; it must pay at least 2 × the risk and the minimum gain after fees and slippage.
    /// </summary>
    public static CryptoPickPlan? BuildTrade(CryptoAnalysis a, bool weakMarket, decimal tickSize, CryptoRecommendationOptions o, out string? whyNot)
    {
        whyNot = null;
        if (!a.Liquid) { whyNot = "illiquid"; return null; }
        if (a.RecentPump) { whyNot = "recent pump or crash"; return null; }
        if (a.Score < o.MinScore) { whyNot = $"score {a.Score} below {o.MinScore}"; return null; }
        if (a.Close <= a.Sma50) { whyNot = "below the 50-day average"; return null; }
        if (a.Rsi > 72) { whyNot = "overbought"; return null; }
        if (a.Atr <= 0) { whyNot = "no price range"; return null; }

        var buyRaw = Math.Max(a.SwingLow20, a.Close - a.Atr);
        if (weakMarket) buyRaw -= a.Atr * 0.5m;
        var buy = RoundDown(Math.Min(buyRaw, a.Close), tickSize);
        if (buy <= 0) { whyNot = "no buy price"; return null; }

        var stop = RoundDown(Math.Max(buy - o.StopAtr * a.Atr, buy * (1 - o.MaxStopPercent / 100m)), tickSize);
        var risk = buy - stop;
        if (risk <= 0 || stop <= 0) { whyNot = "no room for a stop"; return null; }

        var target = RoundDown(Math.Min(a.High60, buy + o.MaxRewardToRisk * risk), tickSize);
        if (target - buy < o.MinRewardToRisk * risk) { whyNot = "target too close for the risk"; return null; }

        var gain = NetReturnPercent(buy, target, o);
        if (gain < o.MinNetGainPercent) { whyNot = $"net gain {gain:0.0}% after costs below {o.MinNetGainPercent:0.0}%"; return null; }

        var reasons = new List<Reason>
        {
            new("buy-near-support", $"Buy near support at {Price(buy)} (20-day low {Price(a.SwingLow20)})", buy),
            new("target", $"Target {Price(target)} (60-day high {Price(a.High60)}): {gain:0.0}% after fees", target),
        };
        if (weakMarket) reasons.Add(new Reason("weak-market", "Bitcoin is below its 50-day average, so the buy price is set lower"));
        return new CryptoPickPlan(buy, stop, target, gain, NetReturnPercent(buy, stop, o), reasons);
    }
}
