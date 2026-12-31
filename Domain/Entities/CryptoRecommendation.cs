using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace dotnetApp.Domain.Entities;

/// <summary>
/// One crypto trade idea made by <c>CryptoRecommendationService</c> from Binance daily candles, for any
/// liquid coin quoted in USDT. Nothing is traded, on paper or for real: each row is kept and graded against
/// later daily candles, after Binance fees and slippage on both sides and against Bitcoin over the same days.
/// Statuses reuse <see cref="RecommendationStatus"/> (Reviewed is not used here).
/// </summary>
public class CryptoRecommendation
{
    [Key]
    public long Id { get; set; }

    /// <summary>The UTC day whose closed daily candle the pick was made from.</summary>
    public DateOnly CandleDate { get; set; }

    /// <summary>Binance spot pair, e.g. <c>SOLUSDT</c>.</summary>
    [Required, MaxLength(30)]
    public string Symbol { get; set; } = string.Empty;

    /// <summary>The coin, e.g. <c>SOL</c>.</summary>
    [Required, MaxLength(20)]
    public string BaseAsset { get; set; } = string.Empty;

    /// <summary>Close of the daily candle on <see cref="CandleDate"/>. Crypto prices can be tiny, so 10 decimals.</summary>
    [Column(TypeName = "decimal(28,10)")] public decimal PriceAtCreate { get; set; }

    [Column(TypeName = "decimal(28,10)")] public decimal BuyPrice { get; set; }

    [Column(TypeName = "decimal(28,10)")] public decimal TargetPrice { get; set; }

    [Column(TypeName = "decimal(28,10)")] public decimal StopLoss { get; set; }

    /// <summary>Net gain at the target after fees and slippage on both sides, in %.</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal NetGainAtTargetPercent { get; set; }

    /// <summary>Net loss at the stop after fees and slippage on both sides, in % (negative).</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal NetLossAtStopPercent { get; set; }

    /// <summary>Last UTC day on which the buy price may still be reached.</summary>
    public DateOnly BuyBy { get; set; }

    /// <summary>Last UTC day the position is held on paper before it is closed at the daily close.</summary>
    public DateOnly? HoldUntil { get; set; }

    /// <summary>Median daily traded value in USDT over the liquidity window, when the pick was made.</summary>
    [Column(TypeName = "decimal(20,2)")] public decimal MedianQuoteVolume { get; set; }

    /// <summary>0–100.</summary>
    public int Score { get; set; }

    /// <summary>Low, Medium or High.</summary>
    [Required, MaxLength(10)]
    public string Confidence { get; set; } = "Low";

    /// <summary>JSON array of reasons: <c>[{"code":"above-sma50","text":"…","value":1.2}]</c>.</summary>
    [Column(TypeName = "text")]
    public string ReasonsJson { get; set; } = "[]";

    [Required, MaxLength(20)]
    public string RuleVersion { get; set; } = string.Empty;

    /// <summary>Bitcoin's daily close on <see cref="CandleDate"/>.</summary>
    [Column(TypeName = "decimal(28,10)")] public decimal? BtcAtCreate { get; set; }

    public RecommendationStatus Status { get; set; } = RecommendationStatus.Waiting;

    public DateOnly? EnteredOn { get; set; }
    [Column(TypeName = "decimal(28,10)")] public decimal? EntryPrice { get; set; }
    [Column(TypeName = "decimal(28,10)")] public decimal? BtcAtEntry { get; set; }

    public DateOnly? ClosedOn { get; set; }
    [Column(TypeName = "decimal(28,10)")] public decimal? ExitPrice { get; set; }
    [Column(TypeName = "decimal(28,10)")] public decimal? BtcAtClose { get; set; }

    /// <summary>Why it closed, in plain words.</summary>
    [MaxLength(200)]
    public string? CloseReason { get; set; }

    /// <summary>Return after fees and slippage on both sides, in %.</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal? NetReturnPercent { get; set; }

    /// <summary>What Bitcoin did over the same days, in %. Null for Bitcoin's own picks.</summary>
    [Column(TypeName = "decimal(9,4)")] public decimal? BtcReturnPercent { get; set; }

    /// <summary>True when the pick beat holding Bitcoin over the same days, after fees. Null until graded, and for Bitcoin itself.</summary>
    public bool? BeatBtc { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One daily run of the crypto recommendation engine. Marks the candle day as done.</summary>
public class CryptoRecommendationRun
{
    [Key]
    public int Id { get; set; }

    public DateOnly CandleDate { get; set; }

    /// <summary>USDT pairs looked at after the stablecoin and volume pre-filter.</summary>
    public int CoinsScanned { get; set; }

    /// <summary>Of those, the ones that passed the liquidity filter and had enough history.</summary>
    public int CoinsLiquid { get; set; }

    public int PicksCreated { get; set; }
    public int Graded { get; set; }

    [MaxLength(20)]
    public string RuleVersion { get; set; } = string.Empty;

    [Column(TypeName = "text")]
    public string? Notes { get; set; }

    public DateTime RanAt { get; set; } = DateTime.UtcNow;
}
