using dotnetApp.Application.Trading.Backtest;
using dotnetApp.Application.Trading.Market;
using dotnetApp.Application.Trading.Strategies;

namespace dotnetApp.Tests;

/// <summary>The BTC volatility swing bot: entries, targets, stop, stale-buy reset, time limit and trend pause.</summary>
public class VolatilitySwingStrategyTests
{
    private const string Sym = "BTCUSDT";
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Bar = TimeSpan.FromMinutes(15);

    /// <summary>Short indicator periods and a fixed 2% swing so a few hours of candles are enough.</summary>
    private static VolatilitySwingSettings Fast(int maxLots = 1, bool pause = false) => new()
    {
        AtrBars = 2,
        HourlyEmaBars = 2,
        TrendEmaBars = 2,
        MinSwing = 0.02m,
        MaxSwing = 0.02m,
        MaxLots = maxLots,
        PauseInDowntrend = pause,
    };

    private sealed class Path
    {
        public List<Candle> Candles { get; } = new();
        private DateTime Next => Start + Bar * Candles.Count;

        public Path Add(decimal open, decimal high, decimal low, decimal close)
        {
            Candles.Add(new Candle
            {
                Symbol = Sym,
                OpenTime = Next,
                CloseTime = Next + Bar - TimeSpan.FromMilliseconds(1),
                Open = open, High = high, Low = low, Close = close, Volume = 1,
            });
            return this;
        }

        public Path Flat(decimal price, double hours)
        {
            for (var i = 0; i < hours * 4; i++) Add(price, price, price, price);
            return this;
        }
    }

    private static BacktestResult Run(VolatilitySwingStrategy strategy, Path path) =>
        BacktestEngine.Run(new BacktestInput
        {
            Strategy = strategy,
            Candles = new Dictionary<CandleFeed, IReadOnlyList<Candle>> { [strategy.Feeds.Candles[0]] = path.Candles },
            From = Start,
            To = Start + Bar * (path.Candles.Count + 1),
            InitialBalance = 1000m,
            CostPerSide = 0.0015m,
            BenchmarkSymbol = Sym,
        });

    [Fact]
    public void Buys_one_swing_under_the_hourly_average_and_sells_one_swing_higher()
    {
        var path = new Path().Flat(100, 12)
            .Add(100, 100, 98, 98.5m)   // dips to the 98 buy price
            .Add(98.5m, 99, 98.5m, 99)
            .Add(99, 100, 99, 100);     // reaches the 99.96 target
        var bot = new VolatilitySwingStrategy(Fast());

        var r = Run(bot, path);

        Assert.Equal(1, r.Buys);
        Assert.Equal(1, r.Sells);
        var trades = r.Trades.OrderBy(t => t.Time).ToList();
        Assert.Equal(98m, trades[0].Price);
        Assert.Equal(99.96m, trades[1].Price);
        Assert.True(trades[1].RealizedPnl > 0);
        // 25% of the account per lot.
        Assert.InRange(trades[0].Quantity * trades[0].Price, 240m, 250m);
    }

    [Fact]
    public void Stop_loss_sells_every_lot_and_starts_the_cooldown()
    {
        var path = new Path().Flat(100, 12)
            .Add(100, 100, 98, 98)      // lot 1 at 98
            .Add(98, 98, 96.04m, 96.5m) // lot 2 at 96.04 (2% under lot 1)
            .Add(96.5m, 96.5m, 90, 90); // falls through the stop at 91.238 (5% under 96.04)
        var bot = new VolatilitySwingStrategy(Fast(maxLots: 2));

        var r = Run(bot, path);

        Assert.Equal(2, r.Buys);
        Assert.Equal(2, r.Sells);
        var sells = r.Trades.Where(t => t.Side == "SELL").ToList();
        Assert.All(sells, t => Assert.Contains("Stop-loss", t.Reason));
        Assert.All(sells, t => Assert.Equal(91.238m, t.Price));
        Assert.Empty(bot.Lots);
        var stopTime = path.Candles[^1].CloseTime;
        Assert.Equal((DateTime?)stopTime.AddHours(12), bot.CooldownUntil);
    }

    [Fact]
    public void After_a_stop_and_a_rally_it_goes_back_to_normal_buy_prices()
    {
        var path = new Path().Flat(100, 12)
            .Add(100, 100, 98, 98)          // lot 1 at 98
            .Add(98, 98, 92, 92)            // stop at 93.1
            .Flat(110, 60)                  // rallies; the re-entry price (below the stop) never fills
            .Add(110, 110, 107.5m, 108);    // dips through the normal buy price (2% under 110)
        var bot = new VolatilitySwingStrategy(Fast());

        var r = Run(bot, path);

        Assert.Equal(2, r.Buys);
        var rebuy = r.Trades.Where(t => t.Side == "BUY").OrderBy(t => t.Time).Last();
        Assert.InRange(rebuy.Price, 107.79m, 107.81m);
    }

    [Fact]
    public void A_stale_buy_price_is_reset_from_current_prices_after_48_hours()
    {
        var path = new Path().Flat(100, 12)  // buy price 98
            .Flat(120, 52)                   // price runs away; 98 never fills
            .Add(120, 120, 117.5m, 118);     // dip through the new buy price (2% under 120)
        var bot = new VolatilitySwingStrategy(Fast());

        var r = Run(bot, path);

        Assert.Equal(1, r.Buys);
        // The hourly average is a hair under 120 after the jump, so the buy price is ~117.6.
        Assert.InRange(r.Trades.Single().Price, 117.59m, 117.61m);
    }

    [Fact]
    public void A_lot_past_the_time_limit_sells_once_it_covers_fees()
    {
        var path = new Path().Flat(100, 12)
            .Add(100, 100, 98, 98.5m)        // buy at 98, target 99.96
            .Flat(98.5m, 5 * 24 + 2);        // never reaches the target, but 98.5 covers both fees
        var bot = new VolatilitySwingStrategy(Fast());

        var r = Run(bot, path);

        Assert.Equal(1, r.Buys);
        Assert.Equal(1, r.Sells);
        var trades = r.Trades.OrderBy(t => t.Time).ToList();
        Assert.Contains("Time limit", trades[1].Reason);
        Assert.True(trades[1].Time - trades[0].Time >= TimeSpan.FromDays(5));
        Assert.True(trades[1].RealizedPnl > 0);
    }

    [Fact]
    public void Does_not_buy_below_a_falling_four_hour_trend()
    {
        Path Falling()
        {
            var p = new Path();
            var price = 100m;
            for (var i = 0; i < 48 * 4; i++)
            {
                var next = Math.Round(price * 0.9975m, 4);
                p.Add(price, price, Math.Round(next * 0.97m, 4), next); // deep wicks that would fill any buy price
                price = next;
            }
            return p;
        }

        var paused = Run(new VolatilitySwingStrategy(Fast(pause: true)), Falling());
        var unpaused = Run(new VolatilitySwingStrategy(Fast(pause: false)), Falling());

        Assert.Equal(0, paused.Buys);
        Assert.True(unpaused.Buys > 0);
    }

    [Fact]
    public void State_round_trips()
    {
        var path = new Path().Flat(100, 12).Add(100, 100, 98, 98.5m);
        var bot = new VolatilitySwingStrategy(Fast());
        Run(bot, path);
        var json = bot.SaveState();

        var restored = new VolatilitySwingStrategy(Fast());
        restored.LoadState(json!);

        Assert.Single(restored.Lots);
        Assert.Equal(98m, restored.Lots[0].Price);
        Assert.Equal(0.02m, restored.Lots[0].Swing);
    }
}
