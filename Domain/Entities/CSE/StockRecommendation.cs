using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace dotnetApp.Domain.Entities;

/// <summary>What a saved recommendation is. Stored as text.</summary>
public enum RecommendationKind
{
    /// <summary>A short-term trade: days to a few weeks.</summary>
    Trade = 1,

    /// <summary>A 3 to 5 year hold, only for stocks with a strong, steady dividend.</summary>
    LongTermHold = 2,

    /// <summary>A verdict on a stock a user already holds.</summary>
    HoldingReview = 3,
}

/// <summary>Where a saved recommendation is in its life. Stored as text.</summary>
public enum RecommendationStatus
{
    /// <summary>Waiting for the price to reach the buy price.</summary>
    Waiting = 1,

    /// <summary>The buy price was reached; the pick is now "held" on paper.</summary>
    Entered = 2,

    /// <summary>Closed at the target sell price.</summary>
    HitTarget = 3,

    /// <summary>Closed at the stop-loss.</summary>
    HitStop = 4,

    /// <summary>Closed at the close after the longest allowed holding time, or when a hold's rule broke.</summary>
    Expired = 5,

    /// <summary>The buy price was never reached before the pick expired. No result.</summary>
    Missed = 6,

    /// <summary>A holding review that has been graded.</summary>
    Reviewed = 7,
}

/// <summary>Verdict on a stock already held. Stored as text.</summary>
public enum HoldingVerdict
{
    Hold = 1,
    Add = 2,
    Trim = 3,
    Sell = 4,
}

/// <summary>
/// One CSE recommendation made by <c>RecommendationService</c> after a session closed. Nothing is
/// traded: each row is kept and graded against later prices, after fees and against the ASPI, so the
/// rules can be judged on their record. Market picks (trades, long-term holds) have no user; holding
/// reviews belong to the user whose portfolio holds the stock.
/// </summary>
public class StockRecommendation
{
    [Key]
    public long Id { get; set; }

    /// <summary>The CSE session whose closing prices the pick was made from.</summary>
    public DateOnly SessionDate { get; set; }

    public RecommendationKind Kind { get; set; }

    /// <summary>Voting-share code, e.g. <c>JKH.N0000</c>.</summary>
    [Required, MaxLength(20)]
    public string Symbol { get; set; } = string.Empty;

    /// <summary>Holding reviews only.</summary>
    [MaxLength(255)]
    public string? UserId { get; set; }

    /// <summary>Holding reviews only.</summary>
    public HoldingVerdict? Verdict { get; set; }

    [MaxLength(100)]
    public string? Sector { get; set; }

    /// <summary>Close on <see cref="SessionDate"/>.</summary>
    [Column(TypeName = "decimal(18,4)")] public decimal PriceAtCreate { get; set; }

    /// <summary>Target buy price (trades and holds). Reviews: null.</summary>
    [Column(TypeName = "decimal(18,4)")] public decimal? BuyPrice { get; set; }

    [Column(TypeName = "decimal(18,4)")] public decimal? TargetPrice { get; set; }

    [Column(TypeName = "decimal(18,4)")] public decimal? StopLoss { get; set; }

    /// <summary>Net gain at the target after fees on both sides, in %.</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal? NetGainAtTargetPercent { get; set; }

    /// <summary>Net loss at the stop after fees on both sides, in % (negative).</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal? NetLossAtStopPercent { get; set; }

    /// <summary>Last session on which the buy price may still be reached.</summary>
    public DateOnly? BuyBy { get; set; }

    /// <summary>Last session the position is held on paper before it is closed at the close.</summary>
    public DateOnly? HoldUntil { get; set; }

    /// <summary>0–100.</summary>
    public int Score { get; set; }

    /// <summary>Low, Medium or High.</summary>
    [Required, MaxLength(10)]
    public string Confidence { get; set; } = "Low";

    /// <summary>JSON array of reasons: <c>[{"code":"pe-below-market","text":"…","value":6.1}]</c>.</summary>
    [Column(TypeName = "text")]
    public string ReasonsJson { get; set; } = "[]";

    [Required, MaxLength(20)]
    public string RuleVersion { get; set; } = string.Empty;

    /// <summary>Dividend per share over the 12 months before the pick (long-term holds), to spot a cut.</summary>
    [Column(TypeName = "decimal(18,4)")] public decimal? DividendPerShareAtCreate { get; set; }

    [Column(TypeName = "decimal(18,4)")] public decimal? AspiAtCreate { get; set; }

    public RecommendationStatus Status { get; set; } = RecommendationStatus.Waiting;

    public DateOnly? EnteredOn { get; set; }
    [Column(TypeName = "decimal(18,4)")] public decimal? EntryPrice { get; set; }
    [Column(TypeName = "decimal(18,4)")] public decimal? AspiAtEntry { get; set; }

    public DateOnly? ClosedOn { get; set; }
    [Column(TypeName = "decimal(18,4)")] public decimal? ExitPrice { get; set; }
    [Column(TypeName = "decimal(18,4)")] public decimal? AspiAtClose { get; set; }

    /// <summary>Why it closed, in plain words.</summary>
    [MaxLength(200)]
    public string? CloseReason { get; set; }

    /// <summary>Dividends per share received while held on paper, after withholding tax.</summary>
    [Column(TypeName = "decimal(18,4)")] public decimal? DividendsReceived { get; set; }

    /// <summary>Return after fees on both sides (and dividends after tax), in %.</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal? NetReturnPercent { get; set; }

    /// <summary>What the ASPI did over the same days, in % (holds also get the market's dividend yield).</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal? AspiReturnPercent { get; set; }

    /// <summary>True when the pick beat the ASPI after fees. Null until graded.</summary>
    public bool? BeatAspi { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One run of the recommendation engine for a session. Marks the session as done.</summary>
public class RecommendationRun
{
    [Key]
    public int Id { get; set; }

    public DateOnly SessionDate { get; set; }

    public int PicksCreated { get; set; }
    public int ReviewsCreated { get; set; }
    public int Graded { get; set; }

    [MaxLength(20)]
    public string RuleVersion { get; set; } = string.Empty;

    [Column(TypeName = "text")]
    public string? Notes { get; set; }

    public DateTime RanAt { get; set; } = DateTime.UtcNow;
}
