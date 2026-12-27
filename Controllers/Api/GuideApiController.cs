using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Controllers.Api;

/// <summary>
/// The welcome guide (the dashboard's step-by-step feature tour): whether to open it on the next
/// visit, and how the user left it last time.
/// </summary>
[ApiController]
[Route("api/guide")]
[Authorize]
public class GuideApiController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppDbContext _db;

    public GuideApiController(UserManager<ApplicationUser> userManager, AppDbContext db)
    {
        _userManager = userManager;
        _db = db;
    }

    public sealed class GuideStateDto
    {
        /// <summary>new, later, completed or skipped.</summary>
        public string Status { get; set; } = UserGuideState.StatusNew;
        /// <summary>The "Show the welcome guide" preference.</summary>
        public bool ShowOnStart { get; set; }
        /// <summary>Open the guide on this visit (read-only).</summary>
        public bool ShouldShow { get; set; }
        public DateTime? CompletedAt { get; set; }
    }

    /// <summary>Send one of the two: how the guide was left, or the preference toggle.</summary>
    public sealed class GuideUpdateDto
    {
        /// <summary>completed, skipped or later.</summary>
        public string? Status { get; set; }
        public bool? ShowOnStart { get; set; }
    }

    private static GuideStateDto ToDto(UserGuideState s) => new()
    {
        Status = s.Status,
        ShowOnStart = s.ShowOnStart,
        ShouldShow = s.ShouldShow,
        CompletedAt = s.CompletedAt,
    };

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var state = await _db.UserGuideStates.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId)
                    ?? new UserGuideState { UserId = userId };
        return Ok(ToDto(state));
    }

    [HttpPut]
    public async Task<IActionResult> Update(GuideUpdateDto dto)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var status = dto.Status?.Trim().ToLowerInvariant();
        if (status == null && dto.ShowOnStart == null)
            return BadRequest(new { message = "Send a status or showOnStart." });
        if (status != null && status is not (UserGuideState.StatusCompleted or UserGuideState.StatusSkipped or UserGuideState.StatusLater))
            return BadRequest(new { message = "Status must be completed, skipped or later." });

        var state = await _db.UserGuideStates.FirstOrDefaultAsync(s => s.UserId == userId);
        if (state == null)
        {
            state = new UserGuideState { UserId = userId };
            _db.UserGuideStates.Add(state);
        }

        var now = DateTime.UtcNow;
        if (status != null) state.Record(status, now);
        if (dto.ShowOnStart is bool show) state.SetShowOnStart(show, now);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException) when (_db.Entry(state).State == EntityState.Added)
        {
            // Two tabs saved the first row at once; the other one won. Apply this change on top of it.
            _db.Entry(state).State = EntityState.Detached;
            var existing = await _db.UserGuideStates.FirstAsync(s => s.UserId == userId);
            if (status != null) existing.Record(status, now);
            if (dto.ShowOnStart is bool again) existing.SetShowOnStart(again, now);
            await _db.SaveChangesAsync();
            state = existing;
        }

        return Ok(ToDto(state));
    }
}
