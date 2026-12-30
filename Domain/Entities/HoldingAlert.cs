using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace dotnetApp.Domain.Entities;

/// <summary>
/// A user's "smarter alerts" switches: automatic notifications about the securities they hold,
/// with no per-symbol alert to set up. One row per user; no row means the feature is off.
/// </summary>
public class HoldingAlertSettings
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string UserId { get; set; } = null!;

    /// <summary>Master switch. Off sends nothing, whatever the other switches say.</summary>
    public bool Enabled { get; set; }

    /// <summary>Notify when a holding moves this many percent in a day (up or down). Null = off.</summary>
    [Column(TypeName = "decimal(6,2)")]
    public decimal? PercentMoveThreshold { get; set; } = 5m;

    /// <summary>Notify when today's CSE share volume is this many times the 20-day average. Null = off.</summary>
    [Column(TypeName = "decimal(6,2)")]
    public decimal? VolumeSpikeMultiplier { get; set; } = 3m;

    /// <summary>Notify when a CSE holding trades above its 52-week high or below its 52-week low.</summary>
    public bool FiftyTwoWeekBreaks { get; set; } = true;

    /// <summary>Notify when CSE announces a dividend for a held stock.</summary>
    public bool NewDividends { get; set; } = true;

    /// <summary>Notify on validated news that mentions a holding.</summary>
    public bool HoldingNews { get; set; } = true;

    /// <summary>Only news with at least this importance (1–10, scored by the news validator).</summary>
    public int MinNewsImportance { get; set; } = 6;

    /// <summary>
    /// When the feature was last switched on. Dividends and news older than this are not sent,
    /// so turning it on doesn't replay a backlog.
    /// </summary>
    public DateTime? EnabledAt { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ApplicationUser User { get; set; } = null!;
}

/// <summary>Kinds of holding alert. Stored as text.</summary>
public enum HoldingAlertKind
{
    PercentMove = 1,
    VolumeSpike = 2,
    FiftyTwoWeekHigh = 3,
    FiftyTwoWeekLow = 4,
    Dividend = 5,
    News = 6,

    /// <summary>A saved CSE pick's price reached its buy price.</summary>
    PickBuyZone = 7,

    /// <summary>A saved CSE pick reached its target sell price.</summary>
    PickTarget = 8,

    /// <summary>A saved CSE pick broke its stop-loss.</summary>
    PickStop = 9,
}

/// <summary>
/// One holding alert that was sent. Doubles as the de-duplication record: the unique
/// (UserId, Symbol, Kind, DedupeKey) index stops the same event notifying twice.
/// </summary>
public class HoldingAlertEvent
{
    [Key]
    public long Id { get; set; }

    [Required, MaxLength(255)]
    public string UserId { get; set; } = null!;

    [Required, MaxLength(30)]
    public string Symbol { get; set; } = null!;

    public HoldingAlertKind Kind { get; set; }

    /// <summary>What makes this event unique within its kind, e.g. the Colombo date or a news article id.</summary>
    [Required, MaxLength(64)]
    public string DedupeKey { get; set; } = null!;

    [Required, MaxLength(200)]
    public string Title { get; set; } = null!;

    [Required, MaxLength(1000)]
    public string Body { get; set; } = null!;

    public DateTime SentAt { get; set; } = DateTime.UtcNow;
}
