using System.Text.Json;
using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Indicators;
using dotnetApp.Application.Trading.Market;

namespace dotnetApp.Application.Trading.Strategies;

/// <summary>
/// Settings for <see cref="AdaptiveGridStrategy"/>. The defaults are <b>AG-1</b>, the rule set committed after the
/// training-window rounds (Dec 2023 → Jun 2025) and then tested once on held-out data (Jul 2025 → Nov 2026).
/// <see cref="PreRegistered"/> is the first design (A0), kept for the record — it lost 67% in backtest.
/// See Docs/adaptive-grid.md for the research.
/// </summary>
public sealed record AdaptiveGridSettings
{
    public string Id { get; init; } = "adaptive-grid-usdt";
    public string Name { get; init; } = "Adaptive Grid (Top 50 USDT)";

    /// <summary>Trading bars. Higher-timeframe regime bars (4h) are aggregated from these.</summary>
    public string Interval { get; init; } = "15m";

    // ── Universe ──
    /// <summary>Pairs actively traded, re-ranked daily (00:00 UTC) by trailing 7-day USDT volume.</summary>
    public int UniverseSize { get; init; } = 50;
    /// <summary>Candidate pairs the engine streams (by 24h volume, refreshed daily) — a little wider than the universe.</summary>
    public int PoolSize { get; init; } = 65;
    public decimal MinDailyQuoteVolume { get; init; } = 5_000_000m;
    public int MinHistoryDays { get; init; } = 7;
    /// <summary>Stable-like filter: daily volatility (from 4h returns) below this → not tradable.</summary>
    public decimal MinDailyVolatility { get; init; } = 0.01m;

    // ── Grid ──
    public int Levels { get; init; } = 5;
    /// <summary>Spacing = this × ATR(14, 4h) / price …</summary>
    public decimal SpacingAtr { get; init; } = 2m;
    /// <summary>… clamped here. 0.8% ≈ 2.7× the 0.3% round-trip cost (2 × 0.1% fee + slippage).</summary>
    public decimal MinSpacing { get; init; } = 0.008m;
    public decimal MaxSpacing { get; init; } = 0.05m;
    /// <summary>Levels above entry a lot sells at; lots bought while the pair is trending up aim higher.</summary>
    public int TargetLevels { get; init; } = 1;
    public int UptrendTargetLevels { get; init; } = 2;

    // ── Regime ──
    public int ErBars { get; init; } = 30;           // Kaufman efficiency ratio over 30 × 4h = 5 days
    public decimal TrendEr { get; init; } = 0.30m;   // ≥ this = trending, below = ranging
    public int TrendEmaBars { get; init; } = 50;     // 4h EMA(50) ≈ 8 days, direction of the trend
    public bool PauseInDowntrend { get; init; } = true;
    /// <summary>"Range broken": in a downtrend and this many spacings below the lowest lot → exit the pair. 0 = off.</summary>
    public decimal BreakSpacings { get; init; } = 0m;
    public int CooldownHours { get; init; } = 48;
    /// <summary>Market regime: BTC daily close above its N-day average = risk-on.</summary>
    public int MarketRegimeDays { get; init; } = 100;
    /// <summary>Lot size multiplier while risk-off (and only ranging pairs are bought).</summary>
    public decimal RiskOffSize { get; init; } = 0m;

    // ── Risk ──
    public decimal LotFraction { get; init; } = 0.02m;        // of equity, per level
    public decimal MaxPairExposure { get; init; } = 0.10m;    // of equity
    public decimal MaxTotalExposure { get; init; } = 0.80m;   // of equity
    public decimal DrawdownBreaker { get; init; } = 0.15m;    // from the 30-day equity peak
    public int BreakerDays { get; init; } = 3;

    /// <summary>Never traded: wrapped / pegged / gold tokens and tokenized equities that sit in the USDT volume list.</summary>
    public string[] ExcludeBases { get; init; } =
    [
        "USDC", "FDUSD", "TUSD", "USDP", "DAI", "BUSD", "EUR", "AEUR", "EURI", "USD1", "XUSD", "USDE", "PYUSD", "RLUSD",
        "BFUSD", "USDS", "RWUSD", "WBTC", "WBETH", "BETH", "PAXG", "XAUT",
    ];

    // ── Inventory control (added in the second research round) ──
    /// <summary>Pairs listed for fewer days than this are not traded (new listings tend to bleed).</summary>
    public int MinListingDays { get; init; } = 180;
    /// <summary>Buy only while price is above a rising 4h EMA (no catching falling knives in slow downtrends).</summary>
    public bool TrendGate { get; init; } = true;
    /// <summary>Exit a pair's lots when a 4h bar closes below EMA − k × ATR. 0 = off.</summary>
    public decimal TrendExitAtr { get; init; } = 1m;
    /// <summary>Buy only if the pair's 30-day return ≥ BTC's 30-day return + this (e.g. −0.10). Null = off.</summary>
    public decimal? MinRelativeStrength { get; init; } = -0.10m;

    /// <summary>AG-1 (the defaults).</summary>
    public static AdaptiveGridSettings Default => new();

    /// <summary>A0: the first design, fixed before any backtest. Kept for the record and for re-running the research.</summary>
    public static AdaptiveGridSettings PreRegistered => new()
    {
        Id = "adaptive-grid-a0", Name = "Adaptive Grid A0 (pre-registered)", SpacingAtr = 0.5m, BreakSpacings = 3m, RiskOffSize = 0.5m,
        MinListingDays = 0, TrendGate = false, TrendExitAtr = 0m, MinRelativeStrength = null,
    };
}

/// <summary>
/// Adaptive intraday grid across the most liquid USDT pairs (AG-1 rules by default).
///
/// Every 15-minute candle, for each pair in today's universe (top 50 by 7-day volume, listed ≥ 180 days):
///   1. sell lots whose target (1 grid level up; 2 if bought in an uptrend) was reached;
///   2. exit the pair when its trend breaks (a 4h close below EMA50 − 1 ATR), then cool down 48h;
///   3. buy empty grid levels the candle traded down to — only while the pair is above a rising 4h EMA50, not
///      lagging BTC by more than 10% over 30 days, BTC is above its 100-day average, the drawdown breaker is off
///      and exposure limits allow;
///   4. re-centre the grid: on price while flat, and ratcheting up while price rallies.
/// Spacing = 2 × the 4h ATR (0.8–5%): the grid waits for real swings, so each round trip earns several times the
/// fees. In backtests this "lose less in bear markets" profile matched BTC over 3 years with a third less drawdown;
/// it did not make money in the 2025–26 bear. Paper trading only.
/// </summary>
public sealed class AdaptiveGridStrategy : TradingStrategyBase, IDynamicUniverseStrategy, IStrategyIntrospection
{
    public const string Btc = "BTCUSDT";
    private static readonly TimeSpan RegimeBar = TimeSpan.FromHours(4);

    private readonly AdaptiveGridSettings _s;
    private readonly Dictionary<string, PairBook> _pairs = new(StringComparer.Ordinal);
    private readonly Sma _btcDaily;
    private HashSet<string> _universe = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _pool;
    private StrategyFeeds _feeds;

    private DateTime _universeDay;
    private DateTime _clock;
    private decimal _lastBtcDailyClose;
    private decimal _equityPeak;
    private DateTime _equityPeakAt;
    private DateTime? _breakerUntil;
    private IReadOnlyDictionary<string, DateTime> _listedAt = new Dictionary<string, DateTime>();

    public AdaptiveGridStrategy(AdaptiveGridSettings settings, IReadOnlyList<string>? pool = null)
    {
        _s = settings;
        _btcDaily = new Sma(settings.MarketRegimeDays);
        _pool = pool ?? [Btc];
        _feeds = BuildFeeds();
    }

    public AdaptiveGridSettings Settings => _s;
    public override string Id => _s.Id;
    public override string Name => _s.Name;
    public override string Description =>
        $"Volatility-scaled grid on the {_s.UniverseSize} most liquid USDT pairs (re-ranked daily). {_s.Levels} levels " +
        $"{_s.SpacingAtr:0.##}× the 4h ATR apart ({_s.MinSpacing:P1}–{_s.MaxSpacing:P0}); each lot sells one level up. Buys only " +
        "above a rising 4h EMA, when the pair isn't lagging BTC and BTC is above its 100-day average; exits a pair when its " +
        "trend breaks. 2% of equity per lot, ≤10% per pair, ≤80% invested.";
    public override string Category => "Systematic";
    public override string Pair => $"Top {_s.UniverseSize} USDT";
    public override string Timeframe => _s.Interval;
    public override StrategyFeeds Feeds => _feeds;

    // ── Dynamic universe (engine side) ─────────────────────────────────────────────────────────────

    public UniverseRequest Universe => new("USDT", _s.PoolSize, _s.Interval, _s.ExcludeBases);

    /// <summary>Pairs that must stay streamed even if they drop out of the pool: anything still held.</summary>
    public IEnumerable<string> RequiredSymbols() =>
        _pairs.Where(kv => kv.Value.Lots.Count > 0).Select(kv => kv.Key).Append(Btc);

    /// <summary>First trading day of each pair (for <see cref="AdaptiveGridSettings.MinListingDays"/>).</summary>
    public void SetListingDates(IReadOnlyDictionary<string, DateTime> listedAt) => _listedAt = listedAt;

    public void SetPool(IReadOnlyList<string> pool)
    {
        _pool = pool.Union(RequiredSymbols()).Distinct(StringComparer.Ordinal).ToList();
        _feeds = BuildFeeds();
    }

    private StrategyFeeds BuildFeeds() => new()
    {
        Candles = _pool.Select(s => new CandleFeed(s, _s.Interval)).Append(new CandleFeed(Btc, "1d")).ToArray(),
        // ~10 days of 15m bars: enough for the 4h EMA(50) and the 7-day volume; 1000 daily BTC bars for the regime.
        WarmupCandles = 1000,
    };

    // ── Market data ────────────────────────────────────────────────────────────────────────────────

    public override void OnCandle(Candle c, string interval, StrategyContext ctx)
    {
        if (interval == "1d")
        {
            if (c.Symbol == Btc) { _btcDaily.Update(c.Close); _lastBtcDailyClose = c.Close; }
            return;
        }
        if (interval != _s.Interval) return;

        if (!_pairs.TryGetValue(c.Symbol, out var p)) _pairs[c.Symbol] = p = new PairBook(_s);
        p.Update(c);

        // Once per bar time: equity peak / breaker, and the daily universe re-rank.
        if (c.CloseTime > _clock)
        {
            _clock = c.CloseTime;
            if (c.OpenTime.Date != _universeDay || _universe.Count == 0)
            {
                _universeDay = c.OpenTime.Date;
                RankUniverse();
            }
            if (!ctx.IsWarmup) UpdateBreaker(ctx);
        }

        if (ctx.IsWarmup || !p.Ready) return;

        var changed = Trade(c, p, ctx);
        if (changed) ctx.MarkStateChanged();
    }

    private bool Trade(Candle c, PairBook p, StrategyContext ctx)
    {
        var changed = false;
        var sym = c.Symbol;

        // 1) Take profit on lots from earlier candles (intra-candle order is unknown, so no same-candle round trips).
        var sold = new List<decimal>();
        for (var i = p.Lots.Count - 1; i >= 0; i--)
        {
            var lot = p.Lots[i];
            if (lot.BoughtAt >= c.OpenTime) continue;
            var target = lot.Price * (1 + lot.Spacing * lot.TargetLevels);
            if (c.High < target) continue;
            if (ctx.SellLot(sym, Math.Max(c.Open, target), lot.Quantity, lot.GrossCost, lot.Fee,
                    $"Grid take-profit +{lot.Spacing * lot.TargetLevels * 100:0.0#}%") is null) continue;
            sold.Add(lot.Price);
            p.Lots.RemoveAt(i);
            changed = true;
        }

        // 2a) Trend lost: a 4h close below EMA − k × ATR → exit the pair, cool down.
        if (p.Lots.Count > 0 && _s.TrendExitAtr > 0 && p.TrendBroken(_s.TrendExitAtr))
        {
            foreach (var lot in p.Lots.ToList())
                if (ctx.SellLot(sym, c.Close, lot.Quantity, lot.GrossCost, lot.Fee, "Trend lost (4h close below EMA − ATR)") is not null)
                    p.Lots.Remove(lot);
            p.CooldownUntil = c.CloseTime.AddHours(_s.CooldownHours);
            p.Anchor = null;
            return true;
        }

        // 2b) Range broken: trending down and well below the lowest lot → cut the pair, cool down.
        if (p.Lots.Count > 0 && _s.BreakSpacings > 0 && p.Regime == PairRegime.Down)
        {
            var lowest = p.Lots.Min(l => l.Price);
            if (c.Close < lowest * (1 - _s.BreakSpacings * p.Spacing))
            {
                foreach (var lot in p.Lots.ToList())
                    if (ctx.SellLot(sym, c.Close, lot.Quantity, lot.GrossCost, lot.Fee, "Range broke in a downtrend") is not null)
                        p.Lots.Remove(lot);
                p.CooldownUntil = c.CloseTime.AddHours(_s.CooldownHours);
                p.Anchor = null;
                return true;
            }
        }

        // 3) Buy empty levels the candle reached.
        if (p.Anchor is { } anchor && CanBuy(c, p, out var sizeMultiplier))
        {
            var equity = Equity(ctx);
            var lotValue = equity * _s.LotFraction * sizeMultiplier;
            for (var level = 1; level <= _s.Levels; level++)
            {
                var price = anchor * (1 - p.GridSpacing * level);
                if (c.Low > price) break; // deeper levels weren't reached either
                if (p.Occupied(price) || sold.Any(s => Math.Abs(s / price - 1) < p.GridSpacing / 2)) continue;
                if (p.Exposure + lotValue > equity * _s.MaxPairExposure) break;
                if (TotalExposure() + lotValue > equity * _s.MaxTotalExposure) break;
                if (lotValue > ctx.Cash || lotValue < PaperAccount.MinNotional) break;

                var fill = Math.Min(c.Open, price);
                var targetLevels = p.Regime == PairRegime.Up ? _s.UptrendTargetLevels : _s.TargetLevels;
                var trade = ctx.Buy(sym, fill, lotValue, $"Grid level {level} buy ({p.GridSpacing * 100:0.0#}% grid, {p.Regime})");
                if (trade is null) break;
                p.Lots.Add(new GridLot(price, p.GridSpacing, targetLevels, trade.Quantity, trade.GrossValue, trade.Fee, c.OpenTime));
                changed = true;
            }
        }

        // 4) Re-centre: on price while flat; ratchet up while price rallies above the grid.
        var spacing = p.Spacing;
        if (p.Anchor is null ||
            (p.Lots.Count == 0 && Math.Abs(c.Close / p.Anchor.Value - 1) > spacing) ||
            c.Close > p.Anchor.Value * (1 + spacing))
        {
            p.Anchor = c.Close;
            p.GridSpacing = spacing;
            changed = true;
        }

        return changed;
    }

    private bool CanBuy(Candle c, PairBook p, out decimal sizeMultiplier)
    {
        sizeMultiplier = 1m;
        if (!_universe.Contains(c.Symbol)) return false;
        if (p.CooldownUntil is { } cd && c.CloseTime < cd) return false;
        if (_breakerUntil is { } b && c.CloseTime < b) return false;
        if (_s.PauseInDowntrend && p.Regime == PairRegime.Down) return false;
        if (_s.TrendGate && !p.TrendUp) return false;
        if (_s.MinRelativeStrength is { } rs && _pairs.TryGetValue(Btc, out var btc) &&
            p.Return30d - btc.Return30d < rs) return false;
        if (!RiskOn)
        {
            if (p.Regime != PairRegime.Range || _s.RiskOffSize <= 0) return false;
            sizeMultiplier = _s.RiskOffSize;
        }
        return true;
    }

    /// <summary>BTC above its 100-day average (unknown → risk-on, so a cold start still trades).</summary>
    public bool RiskOn => !_btcDaily.IsReady || _lastBtcDailyClose >= _btcDaily.Value;

    private decimal TotalExposure() => _pairs.Values.Sum(p => p.Exposure);

    private decimal Equity(StrategyContext ctx) => ctx.Cash + TotalExposure();

    private void UpdateBreaker(StrategyContext ctx)
    {
        var equity = Equity(ctx);
        if (equity > _equityPeak || _clock - _equityPeakAt > TimeSpan.FromDays(30))
        {
            _equityPeak = equity;
            _equityPeakAt = _clock;
        }
        var breakerOff = _breakerUntil is not { } until || _clock >= until;
        if (breakerOff && _equityPeak > 0 && equity < _equityPeak * (1 - _s.DrawdownBreaker))
        {
            _breakerUntil = _clock.AddDays(_s.BreakerDays);
            _equityPeak = equity; // measure the next breaker from here
            _equityPeakAt = _clock;
        }
    }

    private void RankUniverse()
    {
        var minBars = _s.MinHistoryDays * 96;
        _universe = _pairs
            .Where(kv => kv.Value.BarsSeen >= minBars && kv.Value.Ready)
            .Where(kv => !_s.ExcludeBases.Contains(kv.Key.EndsWith("USDT") ? kv.Key[..^4] : kv.Key))
            .Where(kv => kv.Value.QuoteVolume7d / 7 >= _s.MinDailyQuoteVolume)
            .Where(kv => kv.Value.DailyVolatility >= _s.MinDailyVolatility)
            .Where(kv => _s.MinListingDays <= 0 ||
                         (_listedAt.TryGetValue(kv.Key, out var listed) && (_universeDay - listed).TotalDays >= _s.MinListingDays))
            .OrderByDescending(kv => kv.Value.QuoteVolume7d)
            .Take(_s.UniverseSize)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    // ── Views ──────────────────────────────────────────────────────────────────────────────────────

    public override IReadOnlyDictionary<string, decimal> Indicators()
    {
        var active = _pairs.Where(kv => _universe.Contains(kv.Key)).Select(kv => kv.Value).ToList();
        return new Dictionary<string, decimal>
        {
            ["UniversePairs"] = _universe.Count,
            ["PairsWithLots"] = _pairs.Values.Count(p => p.Lots.Count > 0),
            ["OpenLots"] = _pairs.Values.Sum(p => p.Lots.Count),
            ["InvestedUsdt"] = Round(TotalExposure(), 2),
            ["Ranging"] = active.Count(p => p.Regime == PairRegime.Range),
            ["TrendingUp"] = active.Count(p => p.Regime == PairRegime.Up),
            ["TrendingDown"] = active.Count(p => p.Regime == PairRegime.Down),
            ["RiskOn"] = RiskOn ? 1 : 0,
            ["BreakerOn"] = _breakerUntil is { } b && _clock < b ? 1 : 0,
        };
    }

    /// <summary>Per-pair detail for the read-only agent API.</summary>
    public object Describe() => new
    {
        settings = _s,
        marketRegime = new
        {
            riskOn = RiskOn,
            btcDailyClose = _lastBtcDailyClose,
            btcSma = _btcDaily.IsReady ? Round(_btcDaily.Value, 2) : (decimal?)null,
            days = _s.MarketRegimeDays,
        },
        breaker = new { until = _breakerUntil, equityPeak = Round(_equityPeak, 2), peakAt = _equityPeakAt },
        universeDay = _universeDay,
        lastBar = _clock,
        pairs = _pairs
            .Where(kv => _universe.Contains(kv.Key) || kv.Value.Lots.Count > 0)
            .OrderByDescending(kv => kv.Value.QuoteVolume7d)
            .Select(kv => new
            {
                symbol = kv.Key,
                inUniverse = _universe.Contains(kv.Key),
                regime = kv.Value.Regime.ToString(),
                efficiencyRatio = Round(kv.Value.EfficiencyRatio, 3),
                spacingPercent = Round(kv.Value.Spacing * 100, 2),
                gridSpacingPercent = Round(kv.Value.GridSpacing * 100, 2),
                anchor = kv.Value.Anchor,
                last = kv.Value.Last,
                quoteVolume7dUsdt = Round(kv.Value.QuoteVolume7d, 0),
                dailyVolatilityPercent = Round(kv.Value.DailyVolatility * 100, 2),
                cooldownUntil = kv.Value.CooldownUntil,
                exposureUsdt = Round(kv.Value.Exposure, 2),
                lots = kv.Value.Lots.Select(l => new
                {
                    entry = l.Price,
                    target = Round(l.Price * (1 + l.Spacing * l.TargetLevels), 8),
                    quantity = l.Quantity,
                    costUsdt = Round(l.GrossCost + l.Fee, 2),
                    unrealizedUsdt = Round(l.Quantity * kv.Value.Last * 0.999m - l.GrossCost - l.Fee, 2),
                    boughtAt = l.BoughtAt,
                }),
            }),
    };

    // ── State ──────────────────────────────────────────────────────────────────────────────────────

    public override string? SaveState() => JsonSerializer.Serialize(new State(
        _pairs.Where(kv => kv.Value.Lots.Count > 0 || kv.Value.Anchor is not null || kv.Value.CooldownUntil is not null)
            .ToDictionary(kv => kv.Key, kv => new PairState(kv.Value.Anchor, kv.Value.GridSpacing, kv.Value.CooldownUntil, kv.Value.Lots)),
        _breakerUntil, _equityPeak, _equityPeakAt));

    public override void LoadState(string json)
    {
        var s = JsonSerializer.Deserialize<State>(json);
        if (s is null) return;
        foreach (var (sym, ps) in s.Pairs)
        {
            var p = new PairBook(_s) { Anchor = ps.Anchor, GridSpacing = ps.GridSpacing, CooldownUntil = ps.CooldownUntil };
            p.Lots.AddRange(ps.Lots);
            _pairs[sym] = p;
        }
        _breakerUntil = s.BreakerUntil;
        _equityPeak = s.EquityPeak;
        _equityPeakAt = s.EquityPeakAt;
        // Held pairs must be streamed after a restart even if they've left the volume pool.
        SetPool(_pool);
    }

    private sealed record State(Dictionary<string, PairState> Pairs, DateTime? BreakerUntil, decimal EquityPeak, DateTime EquityPeakAt);
    private sealed record PairState(decimal? Anchor, decimal GridSpacing, DateTime? CooldownUntil, List<GridLot> Lots);

    /// <summary>One filled grid level. <see cref="Spacing"/> is the grid's spacing when it was bought.</summary>
    public sealed record GridLot(decimal Price, decimal Spacing, int TargetLevels, decimal Quantity, decimal GrossCost, decimal Fee, DateTime BoughtAt);

    public enum PairRegime { Range, Up, Down }

    /// <summary>Rolling per-pair features, built from the 15m stream (4h bars aggregated here).</summary>
    private sealed class PairBook
    {
        private readonly AdaptiveGridSettings _s;
        private readonly Ema _ema;
        private readonly Atr _atr = new(14);
        private readonly RingBuffer<decimal> _closes4h;
        private readonly RollingStats _ret4h = new(42); // 7 days of 4h returns
        private readonly RingBuffer<decimal> _qv = new(96 * 7);
        private readonly RingBuffer<decimal> _closes30d = new(181); // 30 days of 4h closes
        private decimal _qvSum;
        private DateTime _barStart;
        private decimal _o, _h, _l, _c, _prevEma;
        private bool _hasBar;

        public PairBook(AdaptiveGridSettings s)
        {
            _s = s;
            _ema = new Ema(s.TrendEmaBars);
            _closes4h = new RingBuffer<decimal>(s.ErBars + 1);
        }

        public List<GridLot> Lots { get; } = new();
        public decimal? Anchor { get; set; }
        /// <summary>Spacing the current grid was laid out with (fixed until it re-centres).</summary>
        public decimal GridSpacing { get; set; }
        public DateTime? CooldownUntil { get; set; }
        public decimal Last { get; private set; }
        public int BarsSeen { get; private set; }
        public decimal QuoteVolume7d => _qvSum;
        public PairRegime Regime { get; private set; } = PairRegime.Range;
        public decimal EfficiencyRatio { get; private set; }

        public bool Ready => _atr.IsReady && _ema.IsReady && _closes4h.IsFull && Last > 0;

        /// <summary>Above a rising 4h EMA.</summary>
        public bool TrendUp => _ema.IsReady && Last > _ema.Value && _ema.Value >= _prevEma;

        /// <summary>The last completed 4h bar closed below EMA − k × ATR.</summary>
        public bool TrendBroken(decimal k) => _ema.IsReady && _closes4h.Count > 0 && _closes4h[0] < _ema.Value - k * _atr.Value;

        /// <summary>Return over the last 30 days (or as much history as there is).</summary>
        public decimal Return30d => _closes30d.Count < 2 || _closes30d[_closes30d.Count - 1] <= 0
            ? 0 : _closes30d[0] / _closes30d[_closes30d.Count - 1] - 1;

        /// <summary>Current volatility-scaled spacing.</summary>
        public decimal Spacing => Last <= 0
            ? _s.MinSpacing
            : Math.Clamp(_s.SpacingAtr * _atr.Value / Last, _s.MinSpacing, _s.MaxSpacing);

        public decimal DailyVolatility => _ret4h.IsReady ? _ret4h.StdDev * 2.449m : 0; // √6 four-hour bars per day

        public decimal Exposure => Lots.Sum(l => l.Quantity) * Last;

        public bool Occupied(decimal levelPrice) =>
            Lots.Any(l => Math.Abs(l.Price / levelPrice - 1) < GridSpacing / 2);

        public void Update(Candle c)
        {
            Last = c.Close;
            BarsSeen++;
            var qv = c.QuoteVolume > 0 ? c.QuoteVolume : c.Volume * c.Close;
            if (_qv.Add(qv, out var evicted)) _qvSum -= evicted;
            _qvSum += qv;

            var start = new DateTime(c.OpenTime.Ticks - c.OpenTime.Ticks % RegimeBar.Ticks, DateTimeKind.Utc);
            if (_hasBar && start != _barStart) Close4h();
            if (!_hasBar || start != _barStart)
            {
                _barStart = start; _o = c.Open; _h = c.High; _l = c.Low; _hasBar = true;
            }
            else
            {
                _h = Math.Max(_h, c.High); _l = Math.Min(_l, c.Low);
            }
            _c = c.Close;
        }

        private void Close4h()
        {
            var prevClose = _closes4h.Count > 0 ? _closes4h[0] : _o; // index 0 = newest
            if (prevClose > 0) _ret4h.Update(_c / prevClose - 1);
            _prevEma = _ema.Value;
            _ema.Update(_c);
            _atr.Update(_h, _l, _c);
            _closes4h.Add(_c);
            _closes30d.Add(_c);

            if (!_closes4h.IsFull || !_ema.IsReady) return;
            decimal path = 0;
            for (var i = 0; i < _closes4h.Count - 1; i++) path += Math.Abs(_closes4h[i] - _closes4h[i + 1]);
            var net = _closes4h[0] - _closes4h[_closes4h.Count - 1]; // newest − oldest
            EfficiencyRatio = path == 0 ? 0 : Math.Abs(net) / path;

            Regime = EfficiencyRatio < _s.TrendEr ? PairRegime.Range
                : net > 0 && _c > _ema.Value && _ema.Value >= _prevEma ? PairRegime.Up
                : net < 0 && _c < _ema.Value ? PairRegime.Down
                : PairRegime.Range;
        }
    }
}
