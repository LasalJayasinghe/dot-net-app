using System.ComponentModel.DataAnnotations;

namespace dotnetApp.Domain.Entities;

/// <summary>
/// A user's morning portfolio briefing: whether it is sent, when (Colombo time) and where.
/// One row per user; no row means the briefing is off.
/// </summary>
public class DailyBriefingSettings
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string UserId { get; set; } = null!;

    public bool Enabled { get; set; }

    /// <summary>Colombo local time to send at. Default 08:30, an hour before the CSE opens.</summary>
    public TimeOnly SendAt { get; set; } = new(8, 30);

    /// <summary>Skip Saturdays and Sundays.</summary>
    public bool WeekdaysOnly { get; set; } = true;

    /// <summary>Send the full briefing to the profile's linked Telegram chat.</summary>
    public bool ViaTelegram { get; set; } = true;

    /// <summary>Send a short push summary to the mobile app.</summary>
    public bool ViaPush { get; set; } = true;

    /// <summary>Colombo date of the last briefing sent, so each day sends once.</summary>
    public DateOnly? LastSentOn { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ApplicationUser User { get; set; } = null!;
}
