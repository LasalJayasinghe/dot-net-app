using System.Text.Json;
using System.Text.Json.Nodes;
using dotnetApp.Application.Trading.Agent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Agent;

/// <summary>
/// Read-only MCP server (Model Context Protocol, "Streamable HTTP" transport, JSON responses) exposing the
/// paper-trading bots to Claude Code:
///   claude mcp add --transport http alertme-bots https://&lt;api host&gt;/mcp --header "Authorization: Bearer &lt;Agent__ApiKey&gt;"
/// Implements initialize, ping, tools/list and tools/call. Every tool only reads; there is nothing to change a bot,
/// place an order or touch settings. Auth: the agent API key (<see cref="AgentKeyAttribute"/>).
/// </summary>
[ApiController]
[Route("mcp")]
[AllowAnonymous]
[AgentKey]
public sealed class McpController : ControllerBase
{
    private const string LatestProtocol = "2025-06-18";
    private static readonly string[] SupportedProtocols = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly BotReportService _bots;

    public McpController(BotReportService bots) => _bots = bots;

    /// <summary>No server-initiated stream: the server only answers requests.</summary>
    [HttpGet]
    public IActionResult Get() => StatusCode(StatusCodes.Status405MethodNotAllowed);

    [HttpPost]
    public async Task<IActionResult> Post(CancellationToken ct)
    {
        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(Request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return Ok(Error(null, -32700, "Parse error"));
        }

        if (body is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var msg in batch)
                if (Handle(msg as JsonObject) is { } r) replies.Add(r);
            return replies.Count == 0 ? Accepted() : Content(replies.ToJsonString(), "application/json");
        }

        var reply = Handle(body as JsonObject);
        return reply is null ? Accepted() : Content(reply.ToJsonString(), "application/json");
    }

    /// <summary>Null for notifications (no id): they get 202 Accepted with no body.</summary>
    private JsonObject? Handle(JsonObject? msg)
    {
        if (msg is null) return Error(null, -32600, "Invalid request");
        var id = msg["id"]?.DeepClone();
        var method = msg["method"]?.GetValue<string>();
        if (id is null) return null; // notifications/initialized, cancelled, …

        try
        {
            return method switch
            {
                "initialize" => Result(id, Initialize(msg["params"] as JsonObject)),
                "ping" => Result(id, new JsonObject()),
                "tools/list" => Result(id, new JsonObject { ["tools"] = ToolList() }),
                "tools/call" => Result(id, CallTool(msg["params"] as JsonObject)),
                _ => Error(id, -32601, $"Method not found: {method}"),
            };
        }
        catch (ArgumentException ex)
        {
            return Error(id, -32602, ex.Message);
        }
    }

    private static JsonObject Initialize(JsonObject? p)
    {
        var requested = p?["protocolVersion"]?.GetValue<string>();
        return new JsonObject
        {
            ["protocolVersion"] = requested is not null && SupportedProtocols.Contains(requested) ? requested : LatestProtocol,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "alertme-trading-bots", ["version"] = "1.0.0" },
            ["instructions"] =
                "Read-only access to AlertMe's PAPER-trading bots (simulated $1,000 accounts on live Binance prices; no real " +
                "orders). Start with list_bots, then get_bot / get_strategy_state for a bot. For the adaptive grid " +
                "(adaptive-grid-usdt) the state shows each pair's regime, grid spacing, lots and the market regime; " +
                "get_performance shows realised P/L by exit reason. Parameters can't be changed from here — propose " +
                "changes to the user, who edits the code.",
        };
    }

    private sealed record Tool(string Name, string Description, JsonObject Schema, Func<JsonObject, object?> Run);

    private static JsonObject IdSchema(params (string Name, string Type, string Description)[] extra)
    {
        var props = new JsonObject { ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Bot id from list_bots, e.g. adaptive-grid-usdt" } };
        foreach (var (n, t, d) in extra) props[n] = new JsonObject { ["type"] = t, ["description"] = d };
        return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray("id") };
    }

    private IReadOnlyList<Tool> Tools() =>
    [
        new("list_bots", "Every paper-trading bot: status, equity, P/L, fees, win rate, open positions.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            _ => _bots.ListBots()),
        new("get_bot", "One bot: summary, indicators (regime counts, invested amount…), open positions and recent signals.",
            IdSchema(), a => _bots.GetBot(Id(a))),
        new("get_strategy_state",
            "A strategy's internals: for the adaptive grid, the market regime (BTC vs 100-day average), drawdown breaker, " +
            "settings, and per pair: regime (Range/Up/Down), efficiency ratio, grid spacing, anchor, lots with targets.",
            IdSchema(), a => _bots.GetStrategyState(Id(a))),
        new("get_positions", "A bot's open positions with live value and unrealised P/L.", IdSchema(), a => _bots.GetPositions(Id(a))),
        new("get_trades", "A bot's recent trades, newest first.",
            IdSchema(("limit", "integer", "How many (1–500, default 50)"), ("symbol", "string", "Only this pair, e.g. SOLUSDT")),
            a => _bots.GetTrades(Id(a), a["limit"]?.GetValue<int>() ?? 50, a["symbol"]?.GetValue<string>())),
        new("get_performance", "Realised P/L grouped by exit reason (take-profit vs trend exits…) and by pair.",
            IdSchema(), a => _bots.GetPerformanceBreakdown(Id(a))),
    ];

    private static string Id(JsonObject a) =>
        a["id"]?.GetValue<string>() is { Length: > 0 } id ? id : throw new ArgumentException("'id' is required");

    private JsonArray ToolList()
    {
        var list = new JsonArray();
        foreach (var t in Tools())
            list.Add(new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = t.Schema,
                ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["openWorldHint"] = false },
            });
        return list;
    }

    private JsonObject CallTool(JsonObject? p)
    {
        var name = p?["name"]?.GetValue<string>() ?? throw new ArgumentException("'name' is required");
        var tool = Tools().FirstOrDefault(t => t.Name == name) ?? throw new ArgumentException($"Unknown tool: {name}");
        var args = p["arguments"] as JsonObject ?? new JsonObject();

        var data = tool.Run(args);
        var text = data is null
            ? "Not found — check the bot id with list_bots."
            : JsonSerializer.Serialize(data, Json);
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = data is null,
        };
    }

    private static JsonObject Result(JsonNode id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
}
