using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Controllers.Api;

/// <summary>
/// Smarter alerts on holdings: the user's switches, and the alerts that were sent.
/// The checks themselves run in <c>HoldingAlertJob</c>.
/// </summary>
[ApiController]
[Route("api/holding-alerts")]
[Authorize]
public class HoldingAlertsApiController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppDbContext _db;

    public HoldingAlertsApiController(UserManager<ApplicationUser> userManager, AppDbContext db)
    {
        _userManager = userManager;
        _db = db;
    }

    public sealed class HoldingAlertSettingsDto
    {
        public bool Enabled { get; set; }
        /// <summary>Percent (0.5–50). Null switches the daily-move alert off.</summary>
        public decimal? PercentMoveThreshold { get; set; }
        /// <summary>Times the 20-day average (1.5–20). Null switches the volume alert off.</summary>
        public decimal? VolumeSpikeMultiplier { get; set; }
        public bool FiftyTwoWeekBreaks { get; set; }
        public bool NewDividends { get; set; }
        public bool HoldingNews { get; set; }
        /// <summary>1–10.</summary>
        public int MinNewsImportance { get; set; }
    }

    private static HoldingAlertSettingsDto ToDto(HoldingAlertSettings s) => new()
    {
        Enabled = s.Enabled,
        PercentMoveThreshold = s.PercentMoveThreshold,
        VolumeSpikeMultiplier = s.VolumeSpikeMultiplier,
        FiftyTwoWeekBreaks = s.FiftyTwoWeekBreaks,
        NewDividends = s.NewDividends,
        HoldingNews = s.HoldingNews,
        MinNewsImportance = s.MinNewsImportance,
    };

    /// <summary>The caller's switches; defaults (feature off) when they have never saved any.</summary>
    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var settings = await _db.HoldingAlertSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId)
                       ?? new HoldingAlertSettings { UserId = userId };
        return Ok(ToDto(settings));
    }

    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings(HoldingAlertSettingsDto dto)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        if (dto.PercentMoveThreshold is { } pct && (pct < 0.5m || pct > 50m))
            return BadRequest(new { message = "Daily move must be between 0.5% and 50%." });
        if (dto.VolumeSpikeMultiplier is { } mult && (mult < 1.5m || mult > 20m))
            return BadRequest(new { message = "Volume spike must be between 1.5x and 20x the average." });
        if (dto.MinNewsImportance is < 1 or > 10)
            return BadRequest(new { message = "News importance must be between 1 and 10." });

        var settings = await _db.HoldingAlertSettings.FirstOrDefaultAsync(s => s.UserId == userId);
        if (settings == null)
        {
            settings = new HoldingAlertSettings { UserId = userId };
            _db.HoldingAlertSettings.Add(settings);
        }

        // Switching on (again) starts a fresh window, so old dividends and news aren't replayed.
        if (dto.Enabled && !settings.Enabled) settings.EnabledAt = DateTime.UtcNow;

        settings.Enabled = dto.Enabled;
        settings.PercentMoveThreshold = dto.PercentMoveThreshold;
        settings.VolumeSpikeMultiplier = dto.VolumeSpikeMultiplier;
        settings.FiftyTwoWeekBreaks = dto.FiftyTwoWeekBreaks;
        settings.NewDividends = dto.NewDividends;
        settings.HoldingNews = dto.HoldingNews;
        settings.MinNewsImportance = dto.MinNewsImportance;
        settings.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return Ok(ToDto(settings));
    }

    /// <summary>Holding alerts sent to the caller, newest first (default: last 7 days).</summary>
    [HttpGet("events")]
    public async Task<IActionResult> GetEvents([FromQuery] int limit = 20, [FromQuery] int days = 7)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        limit = Math.Clamp(limit, 1, 100);
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 90));

        var events = await _db.HoldingAlertEvents.AsNoTracking()
            .Where(e => e.UserId == userId && e.SentAt >= since)
            .OrderByDescending(e => e.SentAt)
            .Take(limit)
            .ToListAsync();

        return Ok(events.Select(e => new
        {
            id = e.Id,
            symbol = e.Symbol,
            kind = e.Kind.ToString(),
            title = e.Title,
            body = e.Body,
            // Stored as UTC; MySQL hands it back unmarked, so mark it for the "Z" in the JSON.
            sentAt = DateTime.SpecifyKind(e.SentAt, DateTimeKind.Utc),
        }));
    }
}
