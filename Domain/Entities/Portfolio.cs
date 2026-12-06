using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

public class Portfolio
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = null!;

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = null!; // e.g. "My CSE Growth", "Binance Spot"

    [Required]
    public PortfolioType Type { get; set; } // Stocks, Crypto, Metals, Forex

    [Required]
    [MaxLength(10)]
    public string BaseCurrency { get; set; } = "LKR"; // "LKR" for Stocks, "USDT" for Crypto

    [MaxLength(255)]
    public string? Description { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Uninvested cash in <see cref="BaseCurrency"/>: CSE buying power (LKR) or idle USDT on the exchange.
    /// Moved by buys, sells, deposits and withdrawals; counts towards the portfolio's value.
    /// </summary>
    [Column(TypeName = "decimal(28,8)")]
    public decimal CashBalance { get; set; }

    // Navigation properties
    public ApplicationUser User { get; set; } = null!;
    public ICollection<PortfolioHolding> Holdings { get; set; } = new List<PortfolioHolding>();
    public ICollection<PortfolioTransaction> Transactions { get; set; } = new List<PortfolioTransaction>();
}

/// <summary>Asset class of a portfolio. Stored as its name (text column), so new values need no migration.
/// Details per class live in <c>AssetClassRegistry</c>.</summary>
public enum PortfolioType
{
    Stocks = 1,
    Crypto = 2,
    /// <summary>Gold & silver, held in troy ounces (XAU / XAG), priced from COMEX futures.</summary>
    Metals = 3,
    /// <summary>Foreign currency held as an asset (USD, EUR, …), valued in the base currency.</summary>
    Forex = 4
}
