using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Market;

namespace dotnetApp.Application.Trading.Backtest;

/// <summary>What to replay: a fresh strategy instance and its candles, including warm-up before <see cref="From"/>.</summary>
public sealed class BacktestInput
{
    public required ITradingStrategy Strategy { get; init; }
    public required IReadOnlyDictionary<CandleFeed, IReadOnlyList<Candle>> Candles { get; init; }
    public required DateTime From { get; init; }
    public required DateTime To { get; init; }
    public decimal InitialBalance { get; init; } = 1000m;

    /// <summary>Fee (+ slippage) charged on each side, e.g. 0.0015 = 0.15%.</summary>
    public decimal CostPerSide { get; init; } = 0.0015m;

    /// <summary>The symbol held in the buy-and-hold comparison.</summary>
    public required string BenchmarkSymbol { get; init; }
}

public sealed record EquityPoint(DateTime Time, decimal Equity, decimal Benchmark);

public sealed record BacktestTrade(
    DateTime Time, string Symbol, string Side, decimal Quantity, decimal Price, decimal Fee, decimal? RealizedPnl, string Reason);

public sealed class BacktestResult
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public decimal InitialBalance { get; init; }
    public decimal CostPerSide { get; init; }
    public decimal FinalEquity { get; init; }
    public decimal ReturnPercent { get; init; }
    public decimal? AnnualizedReturnPercent { get; init; }
    public decimal MaxDrawdownPercent { get; init; }
    public string BenchmarkSymbol { get; init; } = "";
    public decimal BenchmarkFinal { get; init; }
    public decimal BenchmarkReturnPercent { get; init; }
    public decimal BenchmarkMaxDrawdownPercent { get; init; }
    /// <summary>Strategy return minus buy-and-hold return, in percentage points.</summary>
    public decimal VsBenchmarkPercent { get; init; }
    public int Buys { get; init; }
    public int Sells { get; init; }
    public decimal? WinRatePercent { get; init; }
    public decimal FeesPaid { get; init; }
    /// <summary>Share of the period with money in the market.</summary>
    public decimal ExposurePercent { get; init; }
    public IReadOnlyList<EquityPoint> Equity { get; init; } = Array.Empty<EquityPoint>();
    /// <summary>The most recent trades (up to <see cref="BacktestEngine.MaxTradesReturned"/>).</summary>
    public IReadOnlyList<BacktestTrade> Trades { get; init; } = Array.Empty<BacktestTrade>();
}

/// <summary>
/// Replays historical candles through a strategy exactly as <see cref="TradingEngine"/> does live:
/// same <see cref="StrategyContext"/>, same <see cref="PaperAccount"/> fills and fees, warm-up candles
/// before <see cref="BacktestInput.From"/> with trading off. Positions are valued as if sold (after the
/// exit cost), and buy-and-hold pays the same costs, so the two are comparable.
/// </summary>
public static class BacktestEngine
{
    public const int MaxEquityPoints = 400;
    public const int MaxTradesReturned = 200;

    public static BacktestResult Run(BacktestInput input)
    {
        if (input.To <= input.From) throw new ArgumentException("The end must be after the start.");

        var cost = input.CostPerSide;
        var state = new BotState
        {
            InitialBalance = input.InitialBalance,
            Cash = input.InitialBalance,
            CreatedAt = input.From,
            IsEnabled = true,
        };
        var account = new PaperAccount(state, cost);
        var ctx = new StrategyContext(account);

        // One time-ordered stream across all feeds (ties keep feed order, like the live channel).
        var feedOrder = input.Candles.Keys.Select((f, i) => (f, i)).ToDictionary(x => x.f, x => x.i);
        var events = input.Candles
            .SelectMany(kv => kv.Value.Select(c => (Feed: kv.Key, Candle: c)))
            .Where(e => e.Candle.CloseTime <= input.To)
            .OrderBy(e => e.Candle.CloseTime)
            .ThenBy(e => feedOrder[e.Feed])
            .ToList();

        var lastPrice = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var trades = new List<BacktestTrade>();
        var equity = new List<EquityPoint>();
        int buys = 0, sells = 0;

        decimal? benchQty = null;
        decimal benchCashLeft = 0;
        DateTime? lastSampleDay = null;
        DateTime? firstLive = null;
        TimeSpan invested = TimeSpan.Zero;
        DateTime? prevTime = null;
        bool prevHolding = false;

        decimal Equity() => state.Cash + state.Holdings.Sum(h =>
            h.Value.Quantity * lastPrice.GetValueOrDefault(h.Key) * (1 - cost));

        decimal Benchmark() => benchQty is { } q
            ? benchCashLeft + q * lastPrice.GetValueOrDefault(input.BenchmarkSymbol) * (1 - cost)
            : input.InitialBalance;

        foreach (var (feed, candle) in events)
        {
            lastPrice[candle.Symbol] = candle.Close;
            var warmup = candle.CloseTime < input.From;

            if (!warmup)
            {
                firstLive ??= candle.CloseTime;

                // Buy and hold: all-in at the first close on or after the start.
                if (benchQty == null && candle.Symbol.Equals(input.BenchmarkSymbol, StringComparison.OrdinalIgnoreCase))
                {
                    var spend = input.InitialBalance / (1 + cost);
                    benchQty = spend / candle.Close;
                    benchCashLeft = 0;
                }

                if (prevTime is { } pt && prevHolding) invested += candle.CloseTime - pt;
                prevTime = candle.CloseTime;
            }

            var lastId = state.Trades.Count > 0 ? state.Trades[^1].Id : null;

            ctx.IsWarmup = warmup;
            ctx.Now = candle.CloseTime;
            input.Strategy.OnCandle(candle, feed.Interval, ctx);

            // New trades since the last event (the account keeps only its latest 1,000).
            for (var i = state.Trades.Count - 1; i >= 0 && state.Trades[i].Id != lastId; i--)
            {
                var t = state.Trades[i];
                if (t.Side == "BUY") buys++; else sells++;
                trades.Add(new BacktestTrade(t.Timestamp, t.Symbol, t.Side, t.Quantity, t.Price, t.Fee, t.RealizedPnl, t.Reason));
            }

            if (warmup) continue;
            prevHolding = state.Holdings.Count > 0;

            // One equity sample per day (UTC), taken after that day's last processed candle.
            var day = candle.CloseTime.Date;
            if (lastSampleDay != day)
            {
                equity.Add(new EquityPoint(candle.CloseTime, Equity(), Benchmark()));
                lastSampleDay = day;
            }
            else
            {
                equity[^1] = new EquityPoint(candle.CloseTime, Equity(), Benchmark());
            }
        }

        var final = Equity();
        var benchFinal = Benchmark();
        var start = firstLive ?? input.From;
        var end = prevTime ?? input.To;
        var years = (decimal)(end - start).TotalDays / 365.25m;
        var ret = (final / input.InitialBalance - 1) * 100;
        var benchRet = (benchFinal / input.InitialBalance - 1) * 100;
        var closed = state.Wins + state.Losses;

        return new BacktestResult
        {
            From = start,
            To = end,
            InitialBalance = input.InitialBalance,
            CostPerSide = cost,
            FinalEquity = Math.Round(final, 2),
            ReturnPercent = Math.Round(ret, 2),
            AnnualizedReturnPercent = years >= 0.25m && final > 0
                ? Math.Round(((decimal)Math.Pow((double)(final / input.InitialBalance), 1 / (double)years) - 1) * 100, 2)
                : null,
            MaxDrawdownPercent = MaxDrawdown(equity.Select(e => e.Equity)),
            BenchmarkSymbol = input.BenchmarkSymbol,
            BenchmarkFinal = Math.Round(benchFinal, 2),
            BenchmarkReturnPercent = Math.Round(benchRet, 2),
            BenchmarkMaxDrawdownPercent = MaxDrawdown(equity.Select(e => e.Benchmark)),
            VsBenchmarkPercent = Math.Round(ret - benchRet, 2),
            Buys = buys,
            Sells = sells,
            WinRatePercent = closed > 0 ? Math.Round((decimal)state.Wins / closed * 100, 1) : null,
            FeesPaid = Math.Round(state.TotalFees, 2),
            ExposurePercent = end > start ? Math.Round((decimal)(invested / (end - start)) * 100, 1) : 0,
            Equity = Downsample(equity, MaxEquityPoints),
            Trades = trades.TakeLast(MaxTradesReturned).Reverse().ToList(),
        };
    }

    /// <summary>Largest fall from a running peak, in percent (positive number).</summary>
    public static decimal MaxDrawdown(IEnumerable<decimal> series)
    {
        decimal peak = 0, worst = 0;
        foreach (var v in series)
        {
            if (v > peak) peak = v;
            if (peak > 0) worst = Math.Max(worst, (peak - v) / peak);
        }
        return Math.Round(worst * 100, 2);
    }

    /// <summary>Keeps every n-th point plus the last, so a chart stays light.</summary>
    public static IReadOnlyList<EquityPoint> Downsample(IReadOnlyList<EquityPoint> points, int max)
    {
        if (points.Count <= max) return points.Select(Round).ToList();
        var step = (int)Math.Ceiling(points.Count / (double)max);
        var result = new List<EquityPoint>();
        for (var i = 0; i < points.Count; i += step) result.Add(Round(points[i]));
        if (result[^1] != Round(points[^1])) result.Add(Round(points[^1]));
        return result;

        static EquityPoint Round(EquityPoint p) => p with { Equity = Math.Round(p.Equity, 2), Benchmark = Math.Round(p.Benchmark, 2) };
    }
}
