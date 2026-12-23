using System.Text.Json;
using dotnetApp.Application.Services.Screens;
using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Controllers.Api;

/// <summary>CSE stock screens: run filters over every stock, and save them with an optional daily alert.</summary>
[ApiController]
[Route("api/screens")]
[Authorize]
public class StockScreensApiController : ControllerBase
{
    /// <summary>Saved screens per user.</summary>
    private const int MaxScreens = 20;

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppDbContext _db;
    private readonly StockScreenService _screens;

    public StockScreensApiController(UserManager<ApplicationUser> userManager, AppDbContext db, StockScreenService screens)
    {
        _userManager = userManager;
        _db = db;
        _screens = screens;
    }

    public sealed class ScreenInput
    {
        public string Name { get; set; } = "";
        public List<ScreenCriterion> Criteria { get; set; } = new();
        public bool AlertOnNewMatches { get; set; }
    }

    public sealed class RunInput
    {
        public List<ScreenCriterion> Criteria { get; set; } = new();
    }

    private static object ToDto(StockScreen s) => new
    {
        id = s.Id,
        name = s.Name,
        criteria = ScreenCriteria.Deserialize(s.CriteriaJson),
        alertOnNewMatches = s.AlertOnNewMatches,
        lastMatchCount = s.LastMatchesJson == null ? (int?)null : (JsonSerializer.Deserialize<List<string>>(s.LastMatchesJson)?.Count ?? 0),
        lastEvaluatedAt = s.LastEvaluatedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : (DateTime?)null,
        createdAt = DateTime.SpecifyKind(s.CreatedAt, DateTimeKind.Utc),
    };

    /// <summary>The fields a filter can use, with labels and units.</summary>
    [HttpGet("fields")]
    public IActionResult Fields() => Ok(ScreenCriteria.FieldInfo);

    /// <summary>Runs filters without saving them.</summary>
    [HttpPost("run")]
    public async Task<IActionResult> Run(RunInput input, CancellationToken ct)
    {
        if (ScreenCriteria.Validate(input.Criteria) is { } error) return BadRequest(new { message = error });
        return Ok(await _screens.RunAsync(input.Criteria, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List()
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var screens = await _db.StockScreens.AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderBy(s => s.Name)
            .ToListAsync();
        return Ok(screens.Select(ToDto));
    }

    [HttpPost]
    public async Task<IActionResult> Create(ScreenInput input)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();
        if (Check(input) is { } error) return BadRequest(new { message = error });

        if (await _db.StockScreens.CountAsync(s => s.UserId == userId) >= MaxScreens)
            return BadRequest(new { message = $"You can save up to {MaxScreens} screens." });

        var screen = new StockScreen
        {
            UserId = userId,
            Name = input.Name.Trim(),
            CriteriaJson = ScreenCriteria.Serialize(input.Criteria),
            AlertOnNewMatches = input.AlertOnNewMatches,
        };
        _db.StockScreens.Add(screen);
        await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(Results), new { id = screen.Id }, ToDto(screen));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, ScreenInput input)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();
        if (Check(input) is { } error) return BadRequest(new { message = error });

        var screen = await _db.StockScreens.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
        if (screen == null) return NotFound();

        var criteriaJson = ScreenCriteria.Serialize(input.Criteria);
        // New filters mean a new baseline: the next daily check records matches without alerting on all of them.
        if (criteriaJson != screen.CriteriaJson || (input.AlertOnNewMatches && !screen.AlertOnNewMatches))
        {
            screen.LastMatchesJson = null;
            screen.LastEvaluatedAt = null;
        }

        screen.Name = input.Name.Trim();
        screen.CriteriaJson = criteriaJson;
        screen.AlertOnNewMatches = input.AlertOnNewMatches;
        screen.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(ToDto(screen));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var deleted = await _db.StockScreens.Where(s => s.Id == id && s.UserId == userId).ExecuteDeleteAsync();
        return deleted == 0 ? NotFound() : NoContent();
    }

    /// <summary>A saved screen's current matches.</summary>
    [HttpGet("{id:int}/results")]
    public async Task<IActionResult> Results(int id, CancellationToken ct)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var screen = await _db.StockScreens.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId, ct);
        if (screen == null) return NotFound();

        return Ok(await _screens.RunAsync(ScreenCriteria.Deserialize(screen.CriteriaJson), ct));
    }

    private static string? Check(ScreenInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) return "Give the screen a name.";
        if (input.Name.Trim().Length > 100) return "Keep the name under 100 characters.";
        return ScreenCriteria.Validate(input.Criteria);
    }
}
