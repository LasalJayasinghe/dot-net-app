using System.Collections.Concurrent;
using dotnetApp.Application.Services.Briefing;
using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Controllers.Api;

/// <summary>The morning portfolio briefing: settings, a preview and a test send.</summary>
[ApiController]
[Route("api/briefing")]
[Authorize]
public class BriefingApiController : ControllerBase
{
    /// <summary>One test send per user per this interval, so the button can't spam Telegram.</summary>
    private static readonly TimeSpan TestCooldown = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, DateTime> LastTestSend = new();

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppDbContext _db;
    private readonly DailyBriefingService _briefing;

    public BriefingApiController(UserManager<ApplicationUser> userManager, AppDbContext db, DailyBriefingService briefing)
    {
        _userManager = userManager;
        _db = db;
        _briefing = briefing;
    }

    public sealed class BriefingSettingsDto
    {
        public bool Enabled { get; set; }
        /// <summary>Colombo time, "HH:mm".</summary>
        public string SendAt { get; set; } = "08:30";
        public bool WeekdaysOnly { get; set; }
        public bool ViaTelegram { get; set; }
        public bool ViaPush { get; set; }
        /// <summary>Whether the profile has a Telegram chat linked (read-only).</summary>
        public bool TelegramLinked { get; set; }
    }

    private async Task<bool> TelegramLinkedAsync(string userId)
    {
        var telegramId = await _db.Profiles.AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => p.TelegramId)
            .FirstOrDefaultAsync();
        return long.TryParse(telegramId, out var id) && id != 0;
    }

    private static BriefingSettingsDto ToDto(DailyBriefingSettings s, bool telegramLinked) => new()
    {
        Enabled = s.Enabled,
        SendAt = s.SendAt.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        WeekdaysOnly = s.WeekdaysOnly,
        ViaTelegram = s.ViaTelegram,
        ViaPush = s.ViaPush,
        TelegramLinked = telegramLinked,
    };

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var settings = await _db.DailyBriefingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId)
                       ?? new DailyBriefingSettings { UserId = userId };
        return Ok(ToDto(settings, await TelegramLinkedAsync(userId)));
    }

    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings(BriefingSettingsDto dto)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        if (!TimeOnly.TryParseExact(dto.SendAt, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var sendAt))
            return BadRequest(new { message = "Send time must be HH:mm, e.g. 08:30." });
        if (dto.Enabled && !dto.ViaTelegram && !dto.ViaPush)
            return BadRequest(new { message = "Pick Telegram, push or both." });

        var settings = await _db.DailyBriefingSettings.FirstOrDefaultAsync(s => s.UserId == userId);
        if (settings == null)
        {
            settings = new DailyBriefingSettings { UserId = userId };
            _db.DailyBriefingSettings.Add(settings);
        }

        settings.Enabled = dto.Enabled;
        settings.SendAt = sendAt;
        settings.WeekdaysOnly = dto.WeekdaysOnly;
        settings.ViaTelegram = dto.ViaTelegram;
        settings.ViaPush = dto.ViaPush;
        settings.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return Ok(ToDto(settings, await TelegramLinkedAsync(userId)));
    }

    /// <summary>Today's briefing as it would be sent right now.</summary>
    [HttpGet("preview")]
    public async Task<IActionResult> Preview(CancellationToken ct)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var briefing = await _briefing.BuildAsync(userId, ct);
        return Ok(new
        {
            briefing.Date,
            briefing.HoldingCount,
            briefing.NetWorthLkr,
            briefing.DayProfitLossLkr,
            briefing.DayProfitLossPercent,
            briefing.Movers,
            briefing.Dividends,
            briefing.News,
            briefing.HoldingAlertsLast24h,
            pushTitle = briefing.PushTitle,
            pushBody = briefing.ToPushBody(),
            text = briefing.ToText(),
        });
    }

    /// <summary>Sends today's briefing now on the saved channels (doesn't count as the day's briefing).</summary>
    [HttpPost("send-test")]
    public async Task<IActionResult> SendTest(CancellationToken ct)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var now = DateTime.UtcNow;
        if (LastTestSend.TryGetValue(userId, out var last) && now - last < TestCooldown)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Wait a minute before sending another test." });
        LastTestSend[userId] = now;

        var settings = await _db.DailyBriefingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, ct)
                       ?? new DailyBriefingSettings { UserId = userId };
        var sent = await _briefing.SendAsync(settings, ct);

        return sent
            ? Ok(new { message = "Briefing sent." })
            : BadRequest(new { message = "Nothing was sent: link Telegram in your profile or sign in on the mobile app." });
    }
}
