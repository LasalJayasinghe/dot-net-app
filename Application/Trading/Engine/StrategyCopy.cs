using dotnetApp.Application.Trading.Market;

namespace dotnetApp.Application.Trading.Engine;

/// <summary>
/// A second, independent run of a strategy under its own id ("{original id}-{suffix}"), so it gets its own paper
/// account and state file (PaperTrading/{id}.json).
///
/// Used for fresh-start copies: the original keeps running with its history and open positions untouched, while
/// the copy starts the first time it runs with a full starting balance, no positions, no carried-over grid levels
/// or schedules, and its own BTC buy-and-hold benchmark from that day. Same rules, so the two can be compared
/// through the same market from different starting points.
///
/// Always wrap a NEW strategy instance (strategies hold indicator and position state), never one that is
/// already registered as a bot.
/// </summary>
public class StrategyCopy : ITradingStrategy
{
    /// <summary>Wraps <paramref name="fresh"/>, keeping the engine-facing interfaces it implements.</summary>
    public static ITradingStrategy Create(ITradingStrategy fresh, string idSuffix, string label) =>
        fresh is IDynamicUniverseStrategy
            ? new DynamicUniverseStrategyCopy(fresh, idSuffix, label)
            : new StrategyCopy(fresh, idSuffix, label);

    protected StrategyCopy(ITradingStrategy inner, string idSuffix, string label)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrWhiteSpace(idSuffix);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (inner is StrategyCopy) throw new ArgumentException("Copy the original strategy, not a copy.", nameof(inner));

        Inner = inner;
        Id = $"{inner.Id}-{idSuffix}";
        Name = $"{inner.Name} ({label})";
        Description = $"Fresh copy of {inner.Name}: same rules, its own paper account started from scratch. {inner.Description}";
    }

    /// <summary>The wrapped strategy instance (its <see cref="ITradingStrategy.Id"/> is the original bot's id).</summary>
    public ITradingStrategy Inner { get; }

    /// <summary>Id of the bot this is a copy of.</summary>
    public string CopyOf => Inner.Id;

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public string Category => Inner.Category;
    public string Pair => Inner.Pair;
    public string Timeframe => Inner.Timeframe;
    public StrategyFeeds Feeds => Inner.Feeds;

    public void OnCandle(Candle candle, string interval, StrategyContext ctx) => Inner.OnCandle(candle, interval, ctx);
    public void OnDepth(DepthSnapshot depth, StrategyContext ctx) => Inner.OnDepth(depth, ctx);
    public void OnAggTrade(in AggTrade trade, StrategyContext ctx) => Inner.OnAggTrade(in trade, ctx);
    public void OnFunding(FundingRate funding, StrategyContext ctx) => Inner.OnFunding(funding, ctx);
    public IReadOnlyDictionary<string, decimal> Indicators() => Inner.Indicators();
    public string? SaveState() => Inner.SaveState();
    public void LoadState(string json) => Inner.LoadState(json);
}

/// <summary>Copy of a strategy whose pairs change over time (e.g. the adaptive grid's top-50 pool).</summary>
internal sealed class DynamicUniverseStrategyCopy : StrategyCopy, IDynamicUniverseStrategy
{
    public DynamicUniverseStrategyCopy(ITradingStrategy inner, string idSuffix, string label)
        : base(inner, idSuffix, label) { }

    private IDynamicUniverseStrategy Dynamic => (IDynamicUniverseStrategy)Inner;

    public UniverseRequest Universe => Dynamic.Universe;
    public IEnumerable<string> RequiredSymbols() => Dynamic.RequiredSymbols();
    public void SetPool(IReadOnlyList<string> pool) => Dynamic.SetPool(pool);
    public void SetListingDates(IReadOnlyDictionary<string, DateTime> listedAt) => Dynamic.SetListingDates(listedAt);
}

public static class StrategyCopyExtensions
{
    /// <summary>The underlying strategy (the wrapped instance for a copy), for type checks such as introspection.</summary>
    public static ITradingStrategy Unwrap(this ITradingStrategy strategy) =>
        strategy is StrategyCopy copy ? copy.Inner : strategy;

    /// <summary>Id of the original bot when this is a fresh-start copy, otherwise null.</summary>
    public static string? CopyOf(this ITradingStrategy strategy) => (strategy as StrategyCopy)?.CopyOf;
}
