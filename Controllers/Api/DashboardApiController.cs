using System.Security.Claims;
using dotnetApp.Application.Services.Assets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Api;

/// <summary>
/// The asset-agnostic home dashboard in one call.
///   GET /api/dashboard/overview — net worth incl. cash + allocation by asset class, market pulse for
///                                 the classes you hold, and today's movers across all holdings.
/// </summary>
[ApiController]
[Route("api/dashboard")]
[Authorize]
public class DashboardApiController : ControllerBase
{
    private readonly DashboardService _dashboard;

    public DashboardApiController(DashboardService dashboard) => _dashboard = dashboard;

    [HttpGet("overview")]
    public async Task<IActionResult> Overview(CancellationToken ct)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        return Ok(await _dashboard.GetOverviewAsync(userId, ct));
    }
}
