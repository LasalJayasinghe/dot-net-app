using System.Text.Json;
using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Indicators;
using dotnetApp.Application.Trading.Market;

namespace dotnetApp.Application.Trading.Strategies;

/// <summary>
/// Settings for <see cref="VolatilitySwingStrategy"/>. The defaults are the design agreed on 23 Dec 2026
/// (BTC first; the coin is a setting so other pairs can be added later). See Docs/volatility-swing.md.
/// </summary>
public sealed record VolatilitySwingSettings
{
    public string Id { get; init; } = "volatility-swing-btc";
    public string Name { get; init; } = "Volatility Swing BTC";

    /// <summary>The coin traded. Only the symbol changes for another pair.</summary>
    public string Symbol { get; init; } = "BTCUSDT";

    /// <summary>Trading bars. The 1h and 4h bars are aggregated from these.</summary>
    public string Interval { get; init; } = "15m";

    // ── Swing size ──
    /// <summary>Swing = this × ATR(14, 4h) / price, clamped to <see cref="MinSwing"/>–<see cref="MaxSwing"/>.</summary>
    public decimal SwingAtr { get; init; } = 1.5m;
    public int AtrBars { get; init; } = 14;
    /// <summary>2% in calm weeks …</summary>
    public decimal MinSwing { get; init; } = 0.02m;
    /// <summary>… up to 3% when the coin moves more.</summary>
    public decimal MaxSwing { get; init; } = 0.03m;

    // ── Entries ──
    /// <summary>The buy price sits one swing under this hourly EMA.</summary>
    public int HourlyEmaBars { get; init; } = 20;
    /// <summary>Lots held at once; each further lot is one swing below the lowest held lot.</summary>
    public int MaxLots { get; init; } = 2;
    /// <summary>Share of equity per lot (so 2 lots = at most half the account invested).</summary>
    public decimal LotFraction { get; init; } = 0.25m;
    /// <summary>An unfilled buy price is dropped and set again from current prices after this long.</summary>
    public int BuyExpiryHours { get; init; } = 48;

    // ── Exits ──
    /// <summary>Sell everything when price falls this far below the lowest lot.</summary>
    public decimal StopBelowLowestLot { get; init; } = 0.05m;
    /// <summary>A lot that hasn't reached its target after this long sells as soon as it covers its fees.</summary>
    public int MaxHoldDays { get; init; } = 5;
    /// <summary>Margin above break-even (after both fees) for the time-limit exit.</summary>
    public decimal TimeExitMargin { get; init; } = 0.001m;

    // ── Trend pause ──
    /// <summary>No buying while price is below a falling 4h EMA of this length.</summary>
    public int TrendEmaBars { get; init; } = 50;
    public bool PauseInDowntrend { get; init; } = true;

    // ── After a stop ──
    public int CooldownHours { get; init; } = 12;
    /// <summary>Re-entry buy price = stop price − this × the hourly ATR (or the normal buy price if lower).</summary>
    public decimal ReentryAtr { get; init; } = 1m;

    public static VolatilitySwingSettings Default => new();
}

/// <summary>
/// Swing trading on one coin (BTC by default) with a volatility-scaled target, expiring buy prices and a stop-loss.
///
/// Every 15-minute candle:
///   1. stop-loss: if price falls 5% below the lowest lot, sell everything and wait 12 hours;
///   2. sell each lot that reached its target (+swing, 2–3%), or that is older than 5 days and covers its fees;
///   3. buy when the candle trades down to the buy price: one swing under the hourly EMA20 for the first lot, one swing
///      under the lowest lot for the second. No buying under a falling 4h EMA50. After a stop the buy price is also
///      at most the stop price − 1 hourly ATR, and it buys only after an hour that closed higher than the one before;
///   4. an unfilled buy price expires after 48 hours and is set again from current prices, so a buy level from before
///      a drop never sits stranded above the market.
/// The swing is 1.5 × the 4h ATR, kept between 2% and 3%. Paper trading only.
/// </summary>
public sealed class VolatilitySwingStrategy : TradingStrategyBase, IStrategyIntrospection
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan FourHours = TimeSpan.FromHours(4);

    private readonly VolatilitySwingSettings _s;
    private readonly BarBuilder _h1 = new(Hour);
    private readonly BarBuilder _h4 = new(FourHours);
    private readonly Ema _emaH1;
    private readonly Atr _atrH1;
    private readonly Ema _emaH4;
    private readonly Atr _atrH4;
    private decimal _prevEmaH4;
    private decimal _lastH1Close, _prevH1Close;

    private readonly List<SwingLot> _lots = new();
    private decimal? _buyPrice;
    private decimal _buySwing;
    private DateTime _buySetAt;
    private DateTime? _cooldownUntil;
    private decimal? _reentryCap;
    private decimal _last;
    private DateTime _clock;

    public VolatilitySwingStrategy() : this(VolatilitySwingSettings.Default) { }

    public VolatilitySwingStrategy(VolatilitySwingSettings settings)
    {
        _s = settings;
        _emaH1 = new Ema(settings.HourlyEmaBars);
        _atrH1 = new Atr(settings.AtrBars);
        _emaH4 = new Ema(settings.TrendEmaBars);
        _atrH4 = new Atr(settings.AtrBars);
        Feeds = new StrategyFeeds
        {
            Candles = [new CandleFeed(settings.Symbol, settings.Interval)],
            // ~10 days of 15m bars: enough for the 4h EMA(50) and ATR(14).
            WarmupCandles = 1000,
        };
    }

    public VolatilitySwingSettings Settings => _s;
    public IReadOnlyList<SwingLot> Lots => _lots;
    public decimal? BuyPrice => _buyPrice;
    public DateTime? CooldownUntil => _cooldownUntil;

    public override string Id => _s.Id;
    public override string Name => _s.Name;
    public override string Description =>
        $"Buys {Base} dips one swing under the hourly EMA{_s.HourlyEmaBars} and sells each lot one swing higher. The swing is " +
        $"{_s.SwingAtr:0.##}× the 4h ATR, kept between {_s.MinSwing:P0} and {_s.MaxSwing:P0}. Up to {_s.MaxLots} lots of " +
        $"{_s.LotFraction:P0} of equity; unfilled buy prices reset after {_s.BuyExpiryHours}h; stop {_s.StopBelowLowestLot:P0} below " +
        $"the lowest lot, then a {_s.CooldownHours}h wait and a lower re-entry; lots older than {_s.MaxHoldDays} days sell once fees " +
        $"are covered. No buying under a falling 4h EMA{_s.TrendEmaBars}.";
    public override string Category => "Systematic";
    public override string Pair => $"{Base}/USDT";
    public override string Timeframe => _s.Interval;
    public override StrategyFeeds Feeds { get; }

    private string Base => _s.Symbol.EndsWith("USDT") ? _s.Symbol[..^4] : _s.Symbol;

    /// <summary>Current swing size (fraction of price).</summary>
    public decimal Swing => _last <= 0 || !_atrH4.IsReady
        ? _s.MinSwing
        : Math.Clamp(_s.SwingAtr * _atrH4.Value / _last, _s.MinSwing, _s.MaxSwing);

    /// <summary>Indicators have enough history to trade.</summary>
    public bool Ready => _emaH1.IsReady && _atrH1.IsReady && _atrH4.IsReady && (!_s.PauseInDowntrend || _emaH4.IsReady);

    /// <summary>Below a falling 4h EMA.</summary>
    public bool InDowntrend => _s.PauseInDowntrend && _emaH4.IsReady && _last < _emaH4.Value && _emaH4.Value < _prevEmaH4;

    public override void OnCandle(Candle c, string interval, StrategyContext ctx)
    {
        if (interval != _s.Interval || c.Symbol != _s.Symbol) return;
        _last = c.Close;
        _clock = c.CloseTime;

        if (_h1.Update(c) is { } h1) OnHourClosed(h1);
        if (_h4.Update(c) is { } h4) OnFourHoursClosed(h4);

        if (ctx.IsWarmup || !Ready) return;
        if (Trade(c, ctx)) ctx.MarkStateChanged();
    }

    private void OnHourClosed(Bar b)
    {
        _emaH1.Update(b.Close);
        _atrH1.Update(b.High, b.Low, b.Close);
        _prevH1Close = _lastH1Close;
        _lastH1Close = b.Close;
    }

    private void OnFourHoursClosed(Bar b)
    {
        _prevEmaH4 = _emaH4.Value;
        _emaH4.Update(b.Close);
        _atrH4.Update(b.High, b.Low, b.Close);
    }

    private bool Trade(Candle c, StrategyContext ctx)
    {
        var sym = _s.Symbol;
        var changed = false;

        // 1) Stop-loss on everything (checked first: intra-candle order is unknown, so assume the worst).
        if (_lots.Count > 0)
        {
            var stop = _lots.Min(l => l.Price) * (1 - _s.StopBelowLowestLot);
            if (c.Low <= stop)
            {
                var fill = Math.Min(c.Open, stop);
                foreach (var lot in _lots.ToList())
                    if (ctx.SellLot(sym, fill, lot.Quantity, lot.GrossCost, lot.Fee,
                            $"Stop-loss {_s.StopBelowLowestLot:P0} below the lowest lot") is not null)
                        _lots.Remove(lot);
                _cooldownUntil = c.CloseTime.AddHours(_s.CooldownHours);
                _reentryCap = fill - _s.ReentryAtr * _atrH1.Value;
                _buyPrice = null;
                return true;
            }
        }

        // 2) Targets and the time limit, for lots bought on earlier candles.
        var breakEvenFactor = (1 + ctx.FeeRate) / (1 - ctx.FeeRate) * (1 + _s.TimeExitMargin);
        for (var i = _lots.Count - 1; i >= 0; i--)
        {
            var lot = _lots[i];
            if (lot.BoughtAt >= c.OpenTime) continue;

            var target = lot.Price * (1 + lot.Swing);
            if (c.High >= target)
            {
                if (ctx.SellLot(sym, Math.Max(c.Open, target), lot.Quantity, lot.GrossCost, lot.Fee,
                        $"Take-profit +{lot.Swing * 100:0.0#}%") is null) continue;
                _lots.RemoveAt(i);
                changed = true;
                continue;
            }

            if (c.CloseTime - lot.BoughtAt >= TimeSpan.FromDays(_s.MaxHoldDays))
            {
                var breakEven = lot.Price * breakEvenFactor;
                if (c.High < breakEven) continue;
                if (ctx.SellLot(sym, Math.Max(c.Open, breakEven), lot.Quantity, lot.GrossCost, lot.Fee,
                        $"Time limit ({_s.MaxHoldDays} days): sold once fees were covered") is null) continue;
                _lots.RemoveAt(i);
                changed = true;
            }
        }
        if (changed && _lots.Count == 0) _buyPrice = null; // flat again: next buy price from current prices

        // 3) Expire a stale buy price, then set one if there's none.
        if (_buyPrice is not null && c.CloseTime - _buySetAt >= TimeSpan.FromHours(_s.BuyExpiryHours))
        {
            _buyPrice = null;
            // The lower re-entry price after a stop gets one window; if it didn't fill, go back to normal buy prices
            // (otherwise a rally after a stop would leave the bot waiting below the old stop for good).
            if (_cooldownUntil is not { } cd || c.CloseTime >= cd) _reentryCap = null;
            changed = true;
        }
        if (_buyPrice is null && _lots.Count < _s.MaxLots)
        {
            SetBuyPrice(c.CloseTime);
            changed = true;
        }

        // 4) Buy when the candle reaches the buy price.
        if (_buyPrice is { } level && _lots.Count < _s.MaxLots && CanBuy(c) && c.Low <= level)
        {
            var equity = ctx.Cash + _lots.Sum(l => l.Quantity) * c.Close;
            var amount = Math.Min(equity * _s.LotFraction, ctx.Cash);
            if (amount >= PaperAccount.MinNotional)
            {
                var fill = Math.Min(c.Open, level);
                var reason = _lots.Count == 0
                    ? $"Lot 1 buy {_buySwing * 100:0.0#}% under the hourly EMA{_s.HourlyEmaBars}"
                    : $"Lot {_lots.Count + 1} buy {_buySwing * 100:0.0#}% under the lowest lot";
                if (_reentryCap is not null) reason += " (re-entry after stop)";
                var trade = ctx.Buy(sym, fill, amount, reason);
                if (trade is not null)
                {
                    _lots.Add(new SwingLot(fill, _buySwing, trade.Quantity, trade.GrossValue, trade.Fee, c.OpenTime));
                    _reentryCap = null;
                    _buyPrice = null;
                    if (_lots.Count < _s.MaxLots) SetBuyPrice(c.CloseTime);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private bool CanBuy(Candle c)
    {
        if (_cooldownUntil is { } until && c.CloseTime < until) return false;
        if (InDowntrend) return false;
        // After a stop: only once an hour has closed higher than the one before (price starting to recover).
        if (_reentryCap is not null && !(_lastH1Close > _prevH1Close && _prevH1Close > 0)) return false;
        return true;
    }

    private void SetBuyPrice(DateTime now)
    {
        var swing = Swing;
        var level = _lots.Count == 0
            ? _emaH1.Value * (1 - swing)
            : _lots.Min(l => l.Price) * (1 - swing);
        if (_reentryCap is { } cap && cap > 0) level = Math.Min(level, cap);
        _buyPrice = level;
        _buySwing = swing;
        _buySetAt = now;
    }

    // ── Views ──────────────────────────────────────────────────────────────────────────────────────

    public override IReadOnlyDictionary<string, decimal> Indicators() => new Dictionary<string, decimal>
    {
        ["Price"] = Round(_last, 2),
        ["SwingPercent"] = Round(Swing * 100, 2),
        ["HourlyEma"] = Round(_emaH1.Value, 2),
        ["BuyPrice"] = Round(_buyPrice ?? 0, 2),
        ["OpenLots"] = _lots.Count,
        ["StopPrice"] = _lots.Count > 0 ? Round(_lots.Min(l => l.Price) * (1 - _s.StopBelowLowestLot), 2) : 0,
        ["Downtrend"] = InDowntrend ? 1 : 0,
        ["CoolingDown"] = _cooldownUntil is { } cd && _clock < cd ? 1 : 0,
    };

    public object Describe() => new
    {
        settings = _s,
        lastBar = _clock,
        price = _last,
        swingPercent = Round(Swing * 100, 2),
        hourlyEma = Round(_emaH1.Value, 2),
        hourlyAtr = Round(_atrH1.Value, 2),
        trendEma4h = Round(_emaH4.Value, 2),
        downtrend = InDowntrend,
        buyPrice = _buyPrice,
        buyPriceSetAt = _buyPrice is null ? (DateTime?)null : _buySetAt,
        buyPriceExpiresAt = _buyPrice is null ? (DateTime?)null : _buySetAt.AddHours(_s.BuyExpiryHours),
        cooldownUntil = _cooldownUntil,
        reentryCap = _reentryCap,
        lots = _lots.Select(l => new
        {
            entry = l.Price,
            target = Round(l.Price * (1 + l.Swing), 2),
            stop = Round(_lots.Min(x => x.Price) * (1 - _s.StopBelowLowestLot), 2),
            quantity = l.Quantity,
            costUsdt = Round(l.GrossCost + l.Fee, 2),
            boughtAt = l.BoughtAt,
            timeLimitAt = l.BoughtAt.AddDays(_s.MaxHoldDays),
        }),
    };

    // ── State ──────────────────────────────────────────────────────────────────────────────────────

    public override string? SaveState() =>
        JsonSerializer.Serialize(new State(_lots.ToList(), _buyPrice, _buySwing, _buySetAt, _cooldownUntil, _reentryCap));

    public override void LoadState(string json)
    {
        var s = JsonSerializer.Deserialize<State>(json);
        if (s is null) return;
        _lots.Clear();
        _lots.AddRange(s.Lots);
        _buyPrice = s.BuyPrice;
        _buySwing = s.BuySwing;
        _buySetAt = s.BuySetAt;
        _cooldownUntil = s.CooldownUntil;
        _reentryCap = s.ReentryCap;
    }

    private sealed record State(
        List<SwingLot> Lots, decimal? BuyPrice, decimal BuySwing, DateTime BuySetAt, DateTime? CooldownUntil, decimal? ReentryCap);

    /// <summary>One bought lot. <see cref="Swing"/> is its target above <see cref="Price"/>.</summary>
    public sealed record SwingLot(decimal Price, decimal Swing, decimal Quantity, decimal GrossCost, decimal Fee, DateTime BoughtAt);

    private readonly record struct Bar(decimal Open, decimal High, decimal Low, decimal Close);

    /// <summary>Builds higher-timeframe bars from the trading stream; returns a bar when it closes.</summary>
    private sealed class BarBuilder(TimeSpan size)
    {
        private DateTime _start;
        private decimal _o, _h, _l, _c;
        private bool _has;

        public Bar? Update(Candle c)
        {
            var start = new DateTime(c.OpenTime.Ticks - c.OpenTime.Ticks % size.Ticks, DateTimeKind.Utc);
            Bar? closed = null;
            if (_has && start != _start) closed = new Bar(_o, _h, _l, _c);
            if (!_has || start != _start)
            {
                _start = start; _o = c.Open; _h = c.High; _l = c.Low; _has = true;
            }
            else
            {
                _h = Math.Max(_h, c.High);
                _l = Math.Min(_l, c.Low);
            }
            _c = c.Close;
            return closed;
        }
    }
}
