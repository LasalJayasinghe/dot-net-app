using System.Text.Json;
using System.Text.Json.Serialization;

namespace dotnetApp.Application.Services.Screens;

/// <summary>What a screen can filter on. Stored by name, so values can be added freely.</summary>
public enum ScreenField
{
    Price,
    ChangePercent,
    PriceToEarnings,
    PriceToBook,
    DividendYield,
    Roe,
    DebtToEquity,
    /// <summary>Market capitalisation in LKR millions.</summary>
    MarketCapMn,
    /// <summary>Today's turnover in LKR millions.</summary>
    TurnoverMn,
    /// <summary>How far below the 52-week high the price is, in percent (0 = at the high).</summary>
    BelowHigh52Percent,
}

public enum ScreenOp
{
    /// <summary>At least.</summary>
    Gte,
    /// <summary>At most.</summary>
    Lte,
}

public sealed record ScreenCriterion(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ScreenField Field,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ScreenOp Op,
    decimal Value);

/// <summary>One CSE stock's figures for screening. A null figure never passes a filter on it.</summary>
public sealed class ScreenRow
{
    public string Symbol { get; init; } = "";
    public string Name { get; init; } = "";
    public decimal Price { get; init; }
    public decimal ChangePercent { get; init; }
    public decimal? PriceToEarnings { get; init; }
    public decimal? PriceToBook { get; init; }
    public decimal? DividendYield { get; init; }
    public decimal? Roe { get; init; }
    public decimal? DebtToEquity { get; init; }
    public decimal? MarketCapMn { get; init; }
    public decimal? TurnoverMn { get; init; }
    public decimal? BelowHigh52Percent { get; init; }

    public decimal? Get(ScreenField field) => field switch
    {
        ScreenField.Price => Price,
        ScreenField.ChangePercent => ChangePercent,
        ScreenField.PriceToEarnings => PriceToEarnings,
        ScreenField.PriceToBook => PriceToBook,
        ScreenField.DividendYield => DividendYield,
        ScreenField.Roe => Roe,
        ScreenField.DebtToEquity => DebtToEquity,
        ScreenField.MarketCapMn => MarketCapMn,
        ScreenField.TurnoverMn => TurnoverMn,
        ScreenField.BelowHigh52Percent => BelowHigh52Percent,
        _ => null,
    };
}

public static class ScreenCriteria
{
    public const int MaxCriteria = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Labels and units for the dashboard's filter picker.</summary>
    public static readonly IReadOnlyList<object> FieldInfo = new object[]
    {
        new { field = nameof(ScreenField.Price), label = "Price", unit = "LKR" },
        new { field = nameof(ScreenField.ChangePercent), label = "Day change", unit = "%" },
        new { field = nameof(ScreenField.PriceToEarnings), label = "P/E", unit = "x" },
        new { field = nameof(ScreenField.PriceToBook), label = "P/BV", unit = "x" },
        new { field = nameof(ScreenField.DividendYield), label = "Dividend yield", unit = "%" },
        new { field = nameof(ScreenField.Roe), label = "ROE", unit = "%" },
        new { field = nameof(ScreenField.DebtToEquity), label = "Debt / equity", unit = "x" },
        new { field = nameof(ScreenField.MarketCapMn), label = "Market cap", unit = "LKR mn" },
        new { field = nameof(ScreenField.TurnoverMn), label = "Turnover today", unit = "LKR mn" },
        new { field = nameof(ScreenField.BelowHigh52Percent), label = "Below 52-week high", unit = "%" },
    };

    /// <summary>A stock matches when it passes every filter; an empty screen matches nothing.</summary>
    public static bool Matches(ScreenRow row, IReadOnlyCollection<ScreenCriterion> criteria)
    {
        if (criteria.Count == 0) return false;
        foreach (var c in criteria)
        {
            if (row.Get(c.Field) is not { } v) return false;
            if (c.Op == ScreenOp.Gte ? v < c.Value : v > c.Value) return false;
        }
        return true;
    }

    /// <summary>Returns an error message, or null when the criteria are usable.</summary>
    public static string? Validate(IReadOnlyCollection<ScreenCriterion>? criteria)
    {
        if (criteria == null || criteria.Count == 0) return "Add at least one filter.";
        if (criteria.Count > MaxCriteria) return $"A screen can have at most {MaxCriteria} filters.";
        foreach (var c in criteria)
        {
            if (!Enum.IsDefined(c.Field)) return "Unknown filter field.";
            if (!Enum.IsDefined(c.Op)) return "Unknown filter operator.";
        }
        return null;
    }

    public static string Serialize(IReadOnlyCollection<ScreenCriterion> criteria) => JsonSerializer.Serialize(criteria, Json);

    public static List<ScreenCriterion> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<ScreenCriterion>();
        try { return JsonSerializer.Deserialize<List<ScreenCriterion>>(json, Json) ?? new List<ScreenCriterion>(); }
        catch (JsonException) { return new List<ScreenCriterion>(); }
    }

    /// <summary>Symbols in <paramref name="current"/> that weren't in <paramref name="previous"/>.</summary>
    public static List<string> NewMatches(IEnumerable<string> current, IEnumerable<string> previous)
    {
        var before = new HashSet<string>(previous, StringComparer.OrdinalIgnoreCase);
        return current.Where(s => !before.Contains(s)).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
