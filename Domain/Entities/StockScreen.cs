using System.ComponentModel.DataAnnotations;

namespace dotnetApp.Domain.Entities;

/// <summary>
/// A user's saved CSE stock screen: a set of filters (P/E, yield, …) and, optionally, an alert when
/// a stock newly starts to match. Filters are stored as JSON so new fields need no migration.
/// </summary>
public class StockScreen
{
    [Key]
    public int Id { get; set; }

    [Required, MaxLength(255)]
    public string UserId { get; set; } = null!;

    [Required, MaxLength(100)]
    public string Name { get; set; } = null!;

    /// <summary>JSON array of <c>ScreenCriterion</c>: <c>[{"field":"PriceToEarnings","op":"lte","value":8}]</c>.</summary>
    [Required]
    public string CriteriaJson { get; set; } = "[]";

    /// <summary>Notify (Telegram + push) after each trading day when stocks start to match.</summary>
    public bool AlertOnNewMatches { get; set; }

    /// <summary>JSON array of the symbols that matched at the last daily check. Null until the first one.</summary>
    public string? LastMatchesJson { get; set; }

    /// <summary>UTC time of the last daily check.</summary>
    public DateTime? LastEvaluatedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ApplicationUser User { get; set; } = null!;
}
