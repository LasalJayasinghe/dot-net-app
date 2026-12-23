using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Indicators;
using dotnetApp.Application.Trading.Market;

namespace dotnetApp.Application.Trading.Backtest;

/// <summary>
/// Long-only trend filter on one CSE stock's daily closes: hold while the fast SMA is above the slow
/// one, cash otherwise. For backtests only (CSE trading isn't automated).
/// </summary>
public sealed class CseSmaTrendStrategy : TradingStrategyBase
{
    private readonly string _symbol;
    private readonly int _fastPeriod, _slowPeriod;
    private readonly Sma _fast, _slow;

    public CseSmaTrendStrategy(string symbol, int fast = 50, int slow = 200)
    {
        _symbol = symbol;
        _fastPeriod = fast;
        _slowPeriod = slow;
        _fast = new Sma(fast);
        _slow = new Sma(slow);
        Feeds = new StrategyFeeds { Candles = [new CandleFeed(symbol, "1d")], WarmupCandles = slow + 5 };
    }

    public override string Id => $"cse-sma-{_fastPeriod}-{_slowPeriod}";
    public override string Name => $"SMA {_fastPeriod}/{_slowPeriod} trend";
    public override string Description =>
        $"Holds the stock while its {_fastPeriod}-day average is above its {_slowPeriod}-day average; cash otherwise.";
    public override string Category => "Trend";
    public override string Pair => _symbol;
    public override string Timeframe => "1d";
    public override StrategyFeeds Feeds { get; }

    public override void OnCandle(Candle c, string interval, StrategyContext ctx)
    {
        _fast.Update(c.Close);
        _slow.Update(c.Close);
        if (ctx.IsWarmup || !_slow.IsReady) return;

        if (!ctx.HasPosition(_symbol) && _fast.Value > _slow.Value)
            ctx.BuyAll(_symbol, c.Close, $"SMA{_fastPeriod} above SMA{_slowPeriod}");
        else if (ctx.HasPosition(_symbol) && _fast.Value < _slow.Value)
            ctx.SellAll(_symbol, c.Close, $"SMA{_fastPeriod} below SMA{_slowPeriod}");
    }
}

/// <summary>
/// Buys a CSE stock when its 14-day RSI drops below 30 and sells when it recovers above 60.
/// For backtests only.
/// </summary>
public sealed class CseRsiReversionStrategy : TradingStrategyBase
{
    private const decimal BuyBelow = 30m, SellAbove = 60m;
    private readonly string _symbol;
    private readonly Rsi _rsi = new(14);

    public CseRsiReversionStrategy(string symbol)
    {
        _symbol = symbol;
        Feeds = new StrategyFeeds { Candles = [new CandleFeed(symbol, "1d")], WarmupCandles = 30 };
    }

    public override string Id => "cse-rsi-reversion";
    public override string Name => "RSI dip buyer";
    public override string Description => "Buys when the 14-day RSI falls below 30 (oversold) and sells when it rises above 60.";
    public override string Category => "Mean reversion";
    public override string Pair => _symbol;
    public override string Timeframe => "1d";
    public override StrategyFeeds Feeds { get; }

    public override void OnCandle(Candle c, string interval, StrategyContext ctx)
    {
        _rsi.Update(c.Close);
        if (ctx.IsWarmup || !_rsi.IsReady) return;

        if (!ctx.HasPosition(_symbol) && _rsi.Value < BuyBelow)
            ctx.BuyAll(_symbol, c.Close, $"RSI {_rsi.Value:0} below {BuyBelow:0}");
        else if (ctx.HasPosition(_symbol) && _rsi.Value > SellAbove)
            ctx.SellAll(_symbol, c.Close, $"RSI {_rsi.Value:0} above {SellAbove:0}");
    }
}
