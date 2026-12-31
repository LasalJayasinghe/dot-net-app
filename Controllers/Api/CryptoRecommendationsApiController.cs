using dotnetApp.Application.Services.Recommendations.Crypto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Api;

/// <summary>
/// Crypto recommendations for every liquid Binance coin quoted in USDT: saved picks with buy price, target,
/// stop-loss and gain after fees, and the scoreboard against Bitcoin. A decision aid from past data, not
/// financial advice; nothing is ever traded.
/// </summary>
[ApiController]
[Route("api/crypto-recommendations")]
[Authorize]
public class CryptoRecommendationsApiController : ControllerBase
{
    private readonly CryptoRecommendationService _service;

    public CryptoRecommendationsApiController(CryptoRecommendationService service) => _service = service;

    /// <summary>Saved picks. <paramref name="status"/>: open | closed | all. Open picks carry the live price.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status = "open", [FromQuery] int take = 100)
        => Ok(await _service.ListPicksAsync(status, take, HttpContext.RequestAborted));

    /// <summary>How closed picks did after fees and against Bitcoin.</summary>
    [HttpGet("scoreboard")]
    public async Task<IActionResult> Scoreboard([FromQuery] string? ruleVersion = null)
        => Ok(await _service.GetScoreboardAsync(ruleVersion, HttpContext.RequestAborted));

    /// <summary>The settings in use (changed in config, e.g. CryptoRecommendations__MinMedianQuoteVolume).</summary>
    [HttpGet("settings")]
    public IActionResult Settings() => Ok(_service.Options);
}

/// <summary>Admin tools for crypto recommendations: run now and recent runs.</summary>
[ApiController]
[Route("api/admin/crypto-recommendations")]
[Authorize(Roles = "Admin")]
public class CryptoRecommendationsAdminController : ControllerBase
{
    private readonly CryptoRecommendationService _service;

    public CryptoRecommendationsAdminController(CryptoRecommendationService service) => _service = service;

    /// <summary>Grades and makes picks for the newest closed daily candle now. <c>force</c> runs again for a day already done.</summary>
    [HttpPost("run")]
    public async Task<IActionResult> Run([FromQuery] bool force = false)
        => Ok(await _service.RunLatestAsync(force, HttpContext.RequestAborted));

    [HttpGet("runs")]
    public async Task<IActionResult> Runs([FromQuery] int take = 20)
        => Ok(await _service.RecentRunsAsync(Math.Clamp(take, 1, 200), HttpContext.RequestAborted));
}
