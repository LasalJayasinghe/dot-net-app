using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Strategies;
using Microsoft.Extensions.Logging.Abstractions;

namespace dotnetApp.Tests;

/// <summary>
/// Fresh-start copies run beside the original bots, so they must never share an id, a state file or
/// strategy state with them, and must keep the interfaces the engine looks for.
/// </summary>
public class StrategyCopyTests
{
    [Fact]
    public void Copy_has_its_own_id_and_name_and_keeps_the_rules()
    {
        var original = new GridStrategy();
        var copy = StrategyCopy.Create(new GridStrategy(), "fresh", "fresh start");

        Assert.Equal("grid-btc-fresh", copy.Id);
        Assert.Equal("Grid BTC (fresh start)", copy.Name);
        Assert.Equal("grid-btc", copy.CopyOf());
        Assert.Null(original.CopyOf());
        Assert.Equal(original.Pair, copy.Pair);
        Assert.Equal(original.Timeframe, copy.Timeframe);
        Assert.Equal(original.Category, copy.Category);
        Assert.Equal(original.Feeds.Candles, copy.Feeds.Candles);
        Assert.IsType<GridStrategy>(copy.Unwrap());
    }

    [Fact]
    public void Copy_of_a_dynamic_universe_strategy_still_gets_its_pairs()
    {
        var copy = StrategyCopy.Create(new AdaptiveGridStrategy(AdaptiveGridSettings.Default), "fresh", "fresh start");
        Assert.IsAssignableFrom<IDynamicUniverseStrategy>(copy);
        Assert.IsAssignableFrom<IStrategyIntrospection>(copy.Unwrap());

        var plain = StrategyCopy.Create(new GridStrategy(), "fresh", "fresh start");
        Assert.False(plain is IDynamicUniverseStrategy);
    }

    [Fact]
    public void Copying_a_copy_is_refused()
    {
        var copy = StrategyCopy.Create(new GridStrategy(), "fresh", "fresh start");
        Assert.Throws<ArgumentException>(() => StrategyCopy.Create(copy, "fresh", "fresh start"));
    }

    [Fact]
    public void Copy_starts_flat_even_when_the_original_holds_positions()
    {
        var dir = Path.Combine(Path.GetTempPath(), "strategy-copy-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The original has an open position and has been running for a while.
            var original = new BotRunner(new GridStrategy(), 0.001m, 1000m, dir, NullLogger.Instance);
            lock (original.Sync)
            {
                original.Account.State.CreatedAt = DateTime.UtcNow.AddMonths(-3);
                original.Account.State.Cash = 400m;
                original.Account.State.Holdings["BTCUSDT"] = new HoldingState
                {
                    Quantity = 0.01m, GrossCost = 600m, EntryFees = 0.6m, OpenedAt = DateTime.UtcNow.AddMonths(-1),
                };
                original.Save();
            }

            var copy = new BotRunner(StrategyCopy.Create(new GridStrategy(), "fresh", "fresh start"),
                0.001m, 1000m, dir, NullLogger.Instance);
            copy.Load();
            lock (copy.Sync) copy.Save();

            var state = copy.Read((s, _, _) => s);
            Assert.Empty(state.Holdings);
            Assert.Equal(1000m, state.Cash);
            Assert.Equal(1000m, state.InitialBalance);
            Assert.True(state.CreatedAt > DateTime.UtcNow.AddMinutes(-5));
            Assert.Null(state.BenchmarkBtcPrice);

            // Separate files; the original's file is not changed by the copy.
            Assert.True(File.Exists(Path.Combine(dir, "grid-btc.json")));
            Assert.True(File.Exists(Path.Combine(dir, "grid-btc-fresh.json")));
            var reloaded = new BotRunner(new GridStrategy(), 0.001m, 1000m, dir, NullLogger.Instance);
            reloaded.Load();
            Assert.Equal(400m, reloaded.Read((s, _, _) => s.Cash));
            Assert.Single(reloaded.Read((s, _, _) => s.Holdings));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
