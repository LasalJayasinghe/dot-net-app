using dotnetApp.Application.Services.Recommendations;
using dotnetApp.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Api;

/// <summary>
/// CSE recommendations: saved picks (short-term trades and long-term dividend holds), the user's holding
/// reviews and the scoreboard. Picks are a decision aid from past data, not financial advice, and are
/// never traded.
/// </summary>
[ApiController]
[Route("api/recommendations")]
[Authorize]
public class RecommendationsApiController : ControllerBase
{
    private readonly RecommendationService _service;
    private readonly UserManager<ApplicationUser> _userManager;

    public RecommendationsApiController(RecommendationService service, UserManager<ApplicationUser> userManager)
    {
        _service = service;
        _userManager = userManager;
    }

    /// <summary>Saved picks. <paramref name="kind"/>: trade | hold | all. <paramref name="status"/>: open | closed | all.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? kind = "all", [FromQuery] string? status = "open", [FromQuery] int take = 100)
        => Ok(await _service.ListPicksAsync(kind, status, take, HttpContext.RequestAborted));

    /// <summary>The signed-in user's latest holding reviews (Hold, Add, Trim or Sell per CSE holding).</summary>
    [HttpGet("holdings")]
    public async Task<IActionResult> Holdings()
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();
        return Ok(await _service.ListHoldingReviewsAsync(userId, HttpContext.RequestAborted));
    }

    /// <summary>How closed picks did after fees and against the ASPI.</summary>
    [HttpGet("scoreboard")]
    public async Task<IActionResult> Scoreboard([FromQuery] string? ruleVersion = null)
        => Ok(await _service.GetScoreboardAsync(ruleVersion, _userManager.GetUserId(User), HttpContext.RequestAborted));

    /// <summary>The settings in use (changed in config, e.g. Recommendations__MinDividendYieldPercent).</summary>
    [HttpGet("settings")]
    public IActionResult Settings() => Ok(_service.Options);
}

/// <summary>Admin tools for recommendations: run now, recent runs, and sectors.</summary>
[ApiController]
[Route("api/admin/recommendations")]
[Authorize(Roles = "Admin")]
public class RecommendationsAdminController : ControllerBase
{
    private readonly RecommendationService _service;

    public RecommendationsAdminController(RecommendationService service) => _service = service;

    /// <summary>Grades and makes picks for the latest recorded session now. <c>force</c> runs again for a session already done.</summary>
    [HttpPost("run")]
    public async Task<IActionResult> Run([FromQuery] bool force = false)
        => Ok(await _service.RunLatestSessionAsync(force, HttpContext.RequestAborted));

    [HttpGet("runs")]
    public async Task<IActionResult> Runs([FromQuery] int take = 20)
        => Ok(await _service.RecentRunsAsync(Math.Clamp(take, 1, 200), HttpContext.RequestAborted));

    /// <summary>Sets sectors: <c>{"JKH": "Diversified Holdings", "COMB": "Banks"}</c>. Empty clears.</summary>
    [HttpPut("sectors")]
    public async Task<IActionResult> Sectors([FromBody] Dictionary<string, string?> sectors)
    {
        if (sectors == null || sectors.Count == 0) return BadRequest(new { message = "Send a symbol → sector map." });
        var changed = await _service.SetSectorsAsync(sectors, HttpContext.RequestAborted);
        return Ok(new { updated = changed });
    }
}
