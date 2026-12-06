using dotnetApp.Application.Trading.Agent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Agent;

/// <summary>
/// Read-only REST view of the paper-trading bots for outside agents (same data as the MCP tools at /mcp).
///   GET /api/agent/bots                          — every bot's headline numbers
///   GET /api/agent/bots/{id}                     — summary, indicators, positions, recent signals
///   GET /api/agent/bots/{id}/state               — strategy internals (regimes, grids, lots, parameters)
///   GET /api/agent/bots/{id}/positions
///   GET /api/agent/bots/{id}/trades?limit=&amp;symbol=
///   GET /api/agent/bots/{id}/performance         — realised P/L by exit reason and by pair
/// Auth: agent API key (<see cref="AgentKeyAttribute"/>). There are no write endpoints.
/// </summary>
[ApiController]
[Route("api/agent/bots")]
[AllowAnonymous]
[AgentKey]
public sealed class AgentBotsController : ControllerBase
{
    private readonly BotReportService _bots;

    public AgentBotsController(BotReportService bots) => _bots = bots;

    [HttpGet]
    public IActionResult List() => Ok(_bots.ListBots());

    [HttpGet("{id}")]
    public IActionResult Get(string id) => _bots.GetBot(id) is { } r ? Ok(r) : NotFound(new { message = "Bot not found." });

    [HttpGet("{id}/state")]
    public IActionResult State(string id) => _bots.GetStrategyState(id) is { } r ? Ok(r) : NotFound(new { message = "Bot not found." });

    [HttpGet("{id}/positions")]
    public IActionResult Positions(string id) => _bots.GetPositions(id) is { } r ? Ok(r) : NotFound(new { message = "Bot not found." });

    [HttpGet("{id}/trades")]
    public IActionResult Trades(string id, [FromQuery] int limit = 100, [FromQuery] string? symbol = null) =>
        _bots.GetTrades(id, limit, symbol) is { } r ? Ok(r) : NotFound(new { message = "Bot not found." });

    [HttpGet("{id}/performance")]
    public IActionResult Performance(string id) =>
        _bots.GetPerformanceBreakdown(id) is { } r ? Ok(r) : NotFound(new { message = "Bot not found." });
}
