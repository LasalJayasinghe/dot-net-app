using System.Text.Json;
using dotnetApp.Application.Trading.Engine;

namespace dotnetApp.Application.Trading.Agent;

/// <summary>
/// Read-only views of the paper-trading bots for outside agents (Claude Code via MCP, or plain REST).
/// Everything is projected <b>and serialized</b> under each bot's lock (strategy state is enumerated lazily, so it must not
/// be read after the lock is released) and returned as JSON; nothing here can change a bot.
/// </summary>
public sealed class BotReportService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TradingEngine _engine;

    private static JsonElement Snap(object o) => JsonSerializer.SerializeToElement(o, Json);

    public BotReportService(TradingEngine engine) => _engine = engine;

    /// <summary>Every bot with its headline numbers.</summary>
    public IReadOnlyList<JsonElement> ListBots() =>
        _engine.Bots.Select(bot => bot.Read((state, strategy, fee) => Snap(Summary(state, strategy, fee)))).ToList();

    /// <summary>One bot: summary, indicators, open positions and the strategy's own state description.</summary>
    public JsonElement? GetBot(string id)
    {
        var bot = _engine.Find(id);
        return bot?.Read((state, strategy, fee) => Snap(new
        {
            summary = Summary(state, strategy, fee),
            strategy = new
            {
                strategy.Id, strategy.Name, strategy.Description, strategy.Category, strategy.Pair, strategy.Timeframe,
                feeds = strategy.Feeds.Candles.Count,
            },
            indicators = strategy.Indicators(),
            positions = Positions(state, fee),
            recentSignals = state.Signals.TakeLast(10).Reverse().Select(s => new { s.Symbol, s.Type, s.Price, s.Reason, s.Time, s.Executed }),
        }));
    }

    /// <summary>Regimes, grids, lots and parameters — for strategies that describe themselves (e.g. the adaptive grid).</summary>
    public JsonElement? GetStrategyState(string id)
    {
        var bot = _engine.Find(id);
        return bot?.Read((_, strategy, _) => Snap(strategy.Unwrap() is IStrategyIntrospection s
            ? s.Describe()
            : new { message = "This strategy doesn't expose internal state; see indicators in get_bot.", indicators = strategy.Indicators() }));
    }

    public JsonElement? GetPositions(string id)
    {
        var bot = _engine.Find(id);
        return bot?.Read((state, _, fee) => Snap(Positions(state, fee)));
    }

    /// <summary>Newest first. <paramref name="symbol"/> narrows to one pair.</summary>
    public JsonElement? GetTrades(string id, int limit, string? symbol = null)
    {
        var bot = _engine.Find(id);
        return bot?.Read((state, _, _) => Snap(state.Trades
            .Where(t => symbol is null || t.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .Reverse()
            .Take(Math.Clamp(limit, 1, 500))
            .Select(t => new
            {
                t.Timestamp, t.Symbol, t.Side, t.Quantity, t.Price, t.GrossValue, t.Fee, t.Reason,
                t.RealizedPnl, t.CostBasis, t.HoldMinutes,
            })
            .ToList()));
    }

    /// <summary>Realised P/L grouped by trade reason (e.g. take-profit vs trend exits) — the first thing to look at when tuning.</summary>
    public JsonElement? GetPerformanceBreakdown(string id)
    {
        var bot = _engine.Find(id);
        return bot?.Read((state, _, _) =>
        {
            var sells = state.Trades.Where(t => t.Side == "SELL").ToList();
            return Snap(new
            {
                note = $"From the last {state.Trades.Count} trades kept in the bot's history (up to {PaperAccount.MaxTrades}).",
                byReason = sells
                    .GroupBy(t => ReasonKey(t.Reason))
                    .Select(g => new
                    {
                        reason = g.Key,
                        count = g.Count(),
                        realizedPnl = Math.Round(g.Sum(t => t.RealizedPnl ?? 0), 2),
                        winRate = Math.Round(g.Count(t => t.RealizedPnl > 0) * 100m / g.Count(), 1),
                        avgHoldHours = Math.Round(g.Average(t => (decimal)(t.HoldMinutes ?? 0)) / 60, 1),
                    })
                    .OrderBy(x => x.realizedPnl),
                bySymbol = sells
                    .GroupBy(t => t.Symbol)
                    .Select(g => new { symbol = g.Key, sells = g.Count(), realizedPnl = Math.Round(g.Sum(t => t.RealizedPnl ?? 0), 2) })
                    .OrderBy(x => x.realizedPnl),
            });
        });
    }

    private static string ReasonKey(string reason)
    {
        var i = reason.IndexOfAny(['(', '+']);
        return (i > 0 ? reason[..i] : reason).Trim();
    }

    private object Summary(BotState state, ITradingStrategy strategy, decimal fee)
    {
        decimal holdings = 0, unrealized = 0;
        foreach (var (symbol, h) in state.Holdings)
        {
            var value = h.Quantity * (_engine.LastPrice(symbol) ?? h.AvgEntryPrice) * (1 - fee);
            holdings += value;
            unrealized += value - h.CostBasis;
        }
        var equity = state.Cash + holdings;
        var closed = state.Wins + state.Losses;
        return new
        {
            id = strategy.Id,
            name = strategy.Name,
            copyOf = strategy.CopyOf(),
            pair = strategy.Pair,
            timeframe = strategy.Timeframe,
            status = state.IsEnabled ? "RUNNING" : "STOPPED",
            startedAt = state.CreatedAt,
            lastEventTime = state.LastEventTime,
            initialBalance = state.InitialBalance,
            equity = Math.Round(equity, 2),
            cash = Math.Round(state.Cash, 2),
            invested = Math.Round(holdings, 2),
            totalPnl = Math.Round(equity - state.InitialBalance, 2),
            totalPnlPct = state.InitialBalance == 0 ? 0 : Math.Round((equity / state.InitialBalance - 1) * 100, 2),
            realizedPnl = Math.Round(state.RealizedPnl, 2),
            unrealizedPnl = Math.Round(unrealized, 2),
            totalFees = Math.Round(state.TotalFees, 2),
            feeRatePerSide = fee,
            closedTrades = closed,
            winRate = closed == 0 ? 0 : Math.Round(state.Wins * 100m / closed, 1),
            openPositions = state.Holdings.Count,
        };
    }

    private IEnumerable<object> Positions(BotState state, decimal fee) =>
        state.Holdings.Select(kv =>
        {
            var price = _engine.LastPrice(kv.Key) ?? kv.Value.AvgEntryPrice;
            var value = kv.Value.Quantity * price * (1 - fee);
            return (object)new
            {
                symbol = kv.Key,
                quantity = kv.Value.Quantity,
                avgEntry = Math.Round(kv.Value.AvgEntryPrice, 8),
                price,
                value = Math.Round(value, 2),
                unrealizedPnl = Math.Round(value - kv.Value.CostBasis, 2),
                unrealizedPct = kv.Value.CostBasis == 0 ? 0 : Math.Round((value / kv.Value.CostBasis - 1) * 100, 2),
                openedAt = kv.Value.OpenedAt,
                kv.Value.StopLoss,
                kv.Value.TakeProfit,
            };
        }).ToList();
}
