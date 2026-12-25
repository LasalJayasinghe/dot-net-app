using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace dotnetApp.Domain.Entities;

/// <summary>
/// Where a user stands with the welcome guide (the step-by-step feature tour in the dashboard).
/// One row per user; no row means they have never seen it, so it shows on their next visit.
/// </summary>
public class UserGuideState
{
    /// <summary>Never seen, or seen and closed without choosing.</summary>
    public const string StatusNew = "new";
    /// <summary>Chose "Show later": shows again on the next visit.</summary>
    public const string StatusLater = "later";
    /// <summary>Went through every step.</summary>
    public const string StatusCompleted = "completed";
    /// <summary>Chose "Skip the tour".</summary>
    public const string StatusSkipped = "skipped";

    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string UserId { get; set; } = null!;

    [Required, MaxLength(16)]
    public string Status { get; set; } = StatusNew;

    /// <summary>
    /// The "Show the welcome guide" preference. Completing or skipping turns it off; turning it back on
    /// shows the guide again on the next visit.
    /// </summary>
    public bool ShowOnStart { get; set; } = true;

    /// <summary>When they last finished every step (kept when they replay it).</summary>
    public DateTime? CompletedAt { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ApplicationUser User { get; set; } = null!;

    /// <summary>Whether the dashboard should open the guide on this user's next visit.</summary>
    [NotMapped]
    public bool ShouldShow => ShowOnStart && (Status == StatusNew || Status == StatusLater);

    /// <summary>
    /// Records how the user left the guide: completed or skipped turns the guide off for good,
    /// "later" keeps it on so it opens again on the next visit.
    /// </summary>
    public void Record(string status, DateTime now)
    {
        switch (status)
        {
            case StatusCompleted:
                Status = StatusCompleted;
                CompletedAt = now;
                ShowOnStart = false;
                break;
            case StatusSkipped:
                Status = StatusSkipped;
                ShowOnStart = false;
                break;
            case StatusLater:
                Status = StatusLater;
                ShowOnStart = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(status), status, "Use completed, skipped or later.");
        }
        UpdatedAt = now;
    }

    /// <summary>
    /// The preference toggle. Turning it on after finishing or skipping the guide shows it again on the
    /// next visit; turning it off stops it opening by itself (it can still be replayed by hand).
    /// </summary>
    public void SetShowOnStart(bool show, DateTime now)
    {
        ShowOnStart = show;
        if (show && (Status == StatusCompleted || Status == StatusSkipped))
            Status = StatusNew;
        UpdatedAt = now;
    }
}
