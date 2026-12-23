using dotnetApp.Application.Services.Reports;

namespace dotnetApp.Tests;

/// <summary>The yearly income report's periods, dividend entitlement and CSV export.</summary>
public class IncomeReportTests
{
    [Fact]
    public void Tax_year_runs_from_april_to_march()
    {
        var (from, to, label) = IncomeReportService.Period(2025, IncomeYearBasis.TaxYear);
        Assert.Equal(new DateOnly(2025, 4, 1), from);
        Assert.Equal(new DateOnly(2026, 3, 31), to);
        Assert.Equal("2025/26", label);

        var cal = IncomeReportService.Period(2026, IncomeYearBasis.Calendar);
        Assert.Equal(new DateOnly(2026, 1, 1), cal.From);
        Assert.Equal(new DateOnly(2026, 12, 31), cal.To);
    }

    [Theory]
    [InlineData("2026-12-23", "2026-12-21")] // Wednesday → Monday
    [InlineData("2026-12-21", "2026-12-17")] // Monday → previous Thursday (skips the weekend)
    [InlineData("2026-12-22", "2026-12-18")] // Tuesday → previous Friday
    public void Shares_must_be_held_two_weekdays_before_the_record_date(string record, string cutoff)
    {
        Assert.Equal(DateOnly.Parse(cutoff), IncomeReportService.EntitlementCutoff(DateOnly.Parse(record)));
    }

    [Fact]
    public void Ledger_entries_move_the_quantity_the_right_way()
    {
        Assert.Equal(100m, IncomeReportService.QuantityEffect(PortfolioTransactionType.Opening, 100m));
        Assert.Equal(50m, IncomeReportService.QuantityEffect(PortfolioTransactionType.Buy, 50m));
        Assert.Equal(-30m, IncomeReportService.QuantityEffect(PortfolioTransactionType.Sell, 30m));
        Assert.Equal(-20m, IncomeReportService.QuantityEffect(PortfolioTransactionType.HoldingAdjustment, -20m));
        Assert.Equal(0m, IncomeReportService.QuantityEffect(PortfolioTransactionType.Deposit, 1000m));
    }

    [Fact]
    public void Csv_has_each_section_and_quotes_commas()
    {
        var report = new IncomeReport
        {
            Label = "2025/26",
            From = new DateOnly(2025, 4, 1),
            To = new DateOnly(2026, 3, 31),
            Dividends = new[]
            {
                new IncomeDividendRow("CSE, main", "JKH.N0000", "John Keells Holdings PLC", new DateTime(2025, 6, 10), null,
                    1000m, 0.5m, 500m, 75m, 425m),
            },
            Sales = new[]
            {
                new IncomeSaleRow("CSE, main", "LKR", new DateTime(2025, 7, 1, 5, 0, 0), "COMB.N0000", 100m, 120m, 134.4m, 11865.6m, 1200m),
            },
            Totals = new[] { new IncomeTotals("LKR", 500m, 75m, 425m, 1200m, 0m, 1200m, 134.4m, 1) },
            Notes = new[] { "Estimated, check your statements." },
        };

        var csv = IncomeReportService.ToCsv(report);
        Assert.Contains("\"CSE, main\",JKH.N0000,John Keells Holdings PLC,2025-06-10,,1000,0.5,500,75,425", csv);
        Assert.Contains("\"CSE, main\",LKR,2025-07-01,COMB.N0000,100,120,134.4,11865.6,1200", csv);
        Assert.Contains("LKR,500,75,425,1200,0,1200,134.4,1", csv);
        Assert.Contains("\"Estimated, check your statements.\"", csv);
    }
}
