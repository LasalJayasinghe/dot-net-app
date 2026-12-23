using System.Globalization;
using System.Text;
using dotnetApp.Domain.Common;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Application.Services.Reports;

/// <summary>Which twelve months a report covers.</summary>
public enum IncomeYearBasis
{
    /// <summary>Sri Lanka's year of assessment: 1 April to 31 March. <c>Year</c> is the April it starts in.</summary>
    TaxYear,
    /// <summary>1 January to 31 December.</summary>
    Calendar,
}

public sealed record IncomeDividendRow(
    string Portfolio, string Symbol, string Company, DateTime RecordDate, DateTime? PaymentDate,
    decimal Shares, decimal PerShare, decimal Gross, decimal TaxWithheld, decimal Net);

public sealed record IncomeSaleRow(
    string Portfolio, string Currency, DateTime Date, string Symbol, decimal Quantity, decimal Price,
    decimal Fees, decimal Proceeds, decimal RealizedProfitLoss);

/// <summary>Totals for one currency (LKR for CSE portfolios, USDT for crypto, …).</summary>
public sealed record IncomeTotals(
    string Currency, decimal DividendsGross, decimal DividendTax, decimal DividendsNet,
    decimal RealizedGains, decimal RealizedLosses, decimal NetRealized, decimal FeesPaid, int Sales);

public sealed class IncomeReport
{
    public string Label { get; init; } = "";
    public IncomeYearBasis Basis { get; init; }
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
    public decimal DividendTaxRate { get; init; }
    public IReadOnlyList<IncomeTotals> Totals { get; init; } = Array.Empty<IncomeTotals>();
    public IReadOnlyList<IncomeDividendRow> Dividends { get; init; } = Array.Empty<IncomeDividendRow>();
    public IReadOnlyList<IncomeSaleRow> Sales { get; init; } = Array.Empty<IncomeSaleRow>();
    /// <summary>Plain-language caveats about how the figures were worked out.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// A year's investment income for tax time: dividends earned on CSE holdings (estimated from the
/// portfolio ledger and CSE dividend announcements, with withholding tax), realized gains and losses
/// from sells, and fees paid. Everything comes from data the app already stores.
/// </summary>
public class IncomeReportService
{
    /// <summary>Default withholding tax on CSE dividends (configurable: IncomeReport__DividendTaxRate).</summary>
    public const decimal DefaultDividendTaxRate = 0.15m;

    /// <summary>Weekdays before the record date by which shares must be held (CSE settles T+2).</summary>
    public const int EntitlementWeekdays = 2;

    private readonly AppDbContext _db;
    private readonly decimal _taxRate;

    public IncomeReportService(AppDbContext db, IConfiguration config)
    {
        _db = db;
        _taxRate = Math.Clamp(config.GetValue("IncomeReport:DividendTaxRate", DefaultDividendTaxRate), 0m, 0.5m);
    }

    public static (DateOnly From, DateOnly To, string Label) Period(int year, IncomeYearBasis basis) => basis switch
    {
        IncomeYearBasis.TaxYear => (new DateOnly(year, 4, 1), new DateOnly(year + 1, 3, 31), $"{year}/{(year + 1) % 100:00}"),
        _ => (new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), year.ToString(CultureInfo.InvariantCulture)),
    };

    /// <summary>The last day a buy counts for a dividend: <see cref="EntitlementWeekdays"/> weekdays before the record date.</summary>
    public static DateOnly EntitlementCutoff(DateOnly recordDate)
    {
        var d = recordDate;
        var left = EntitlementWeekdays;
        while (left > 0)
        {
            d = d.AddDays(-1);
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) left--;
        }
        return d;
    }

    /// <summary>Signed change in quantity a ledger entry made.</summary>
    public static decimal QuantityEffect(PortfolioTransactionType type, decimal quantity) => type switch
    {
        PortfolioTransactionType.Opening or PortfolioTransactionType.Buy => quantity,
        PortfolioTransactionType.Sell => -quantity,
        PortfolioTransactionType.HoldingAdjustment => quantity, // already a signed delta
        _ => 0m,
    };

    private static DateOnly ColomboDate(DateTime utc) => DateOnly.FromDateTime(utc + ColomboTime.Offset);

    public async Task<IncomeReport> BuildAsync(string userId, int year, IncomeYearBasis basis, CancellationToken ct = default)
    {
        var (from, to, label) = Period(year, basis);

        var portfolios = await _db.Portfolios.AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => new { p.Id, p.Name, p.Type, p.BaseCurrency })
            .ToListAsync(ct);
        var ids = portfolios.Select(p => p.Id).ToList();
        var byId = portfolios.ToDictionary(p => p.Id);

        // The ledger up to the end of the period (UTC bounds a little wide; filtered by Colombo date below).
        var untilUtc = to.ToDateTime(TimeOnly.MaxValue) - ColomboTime.Offset;
        var ledger = await _db.PortfolioTransactions.AsNoTracking()
            .Where(t => ids.Contains(t.PortfolioId) && t.ExecutedAt <= untilUtc)
            .OrderBy(t => t.ExecutedAt).ThenBy(t => t.Id)
            .ToListAsync(ct);

        // ── Sales and fees ──
        var inPeriod = ledger.Where(t => ColomboDate(t.ExecutedAt) >= from && ColomboDate(t.ExecutedAt) <= to).ToList();
        var sales = inPeriod
            .Where(t => t.Type == PortfolioTransactionType.Sell)
            .Select(t => new IncomeSaleRow(
                byId[t.PortfolioId].Name, byId[t.PortfolioId].BaseCurrency, t.ExecutedAt, t.Symbol ?? "",
                t.Quantity ?? 0, t.Price ?? 0, t.Fees, t.CashChange, t.RealizedProfitLoss ?? 0))
            .ToList();

        // ── Dividends on CSE holdings ──
        var stockLedger = ledger
            .Where(t => byId[t.PortfolioId].Type == PortfolioType.Stocks && t.Symbol != null && t.Quantity != null)
            .ToList();
        var bases = stockLedger.Select(t => CseSymbols.BaseOf(t.Symbol!)).Distinct().ToList();

        var fromDt = from.ToDateTime(TimeOnly.MinValue);
        var toDt = to.ToDateTime(TimeOnly.MinValue);
        var announced = bases.Count == 0
            ? new List<Domain.Entities.Dividend>()
            : await _db.Dividends.AsNoTracking()
                .Where(d => bases.Contains(d.BaseSymbol) && d.RecordDate >= fromDt && d.RecordDate <= toDt)
                .OrderBy(d => d.RecordDate)
                .ToListAsync(ct);

        var dividends = new List<IncomeDividendRow>();
        foreach (var group in stockLedger.GroupBy(t => (t.PortfolioId, Symbol: CseSymbols.ToLookup(t.Symbol!))))
        {
            var isNonVoting = group.Key.Symbol.Contains(".X", StringComparison.OrdinalIgnoreCase);
            var baseSymbol = CseSymbols.BaseOf(group.Key.Symbol);

            foreach (var d in announced.Where(d => d.BaseSymbol == baseSymbol))
            {
                var perShare = isNonVoting ? d.NonVotingDivPerShare : d.VotingDivPerShare;
                if (perShare <= 0) continue;

                var cutoff = EntitlementCutoff(DateOnly.FromDateTime(d.RecordDate));
                var shares = group
                    .Where(t => ColomboDate(t.ExecutedAt) <= cutoff)
                    .Sum(t => QuantityEffect(t.Type, t.Quantity!.Value));
                if (shares <= 0) continue;

                var gross = Math.Round(shares * perShare, 2);
                var tax = Math.Round(gross * _taxRate, 2);
                dividends.Add(new IncomeDividendRow(
                    byId[group.Key.PortfolioId].Name, group.Key.Symbol, d.CompanyName, d.RecordDate, d.PaymentDate,
                    shares, perShare, gross, tax, gross - tax));
            }
        }
        dividends = dividends.OrderBy(d => d.RecordDate).ThenBy(d => d.Symbol).ToList();

        // ── Totals per currency ──
        var currencies = portfolios.Select(p => p.BaseCurrency).Distinct().OrderBy(c => c == "LKR" ? 0 : 1).ThenBy(c => c);
        var totals = new List<IncomeTotals>();
        foreach (var currency in currencies)
        {
            var divs = currency == "LKR" ? dividends : new List<IncomeDividendRow>();
            var curSales = sales.Where(s => s.Currency == currency).ToList();
            var fees = inPeriod.Where(t => byId[t.PortfolioId].BaseCurrency == currency).Sum(t => t.Fees);
            var gains = curSales.Where(s => s.RealizedProfitLoss > 0).Sum(s => s.RealizedProfitLoss);
            var losses = curSales.Where(s => s.RealizedProfitLoss < 0).Sum(s => s.RealizedProfitLoss);
            if (divs.Count == 0 && curSales.Count == 0 && fees == 0) continue;

            totals.Add(new IncomeTotals(currency,
                divs.Sum(d => d.Gross), divs.Sum(d => d.TaxWithheld), divs.Sum(d => d.Net),
                Math.Round(gains, 2), Math.Round(losses, 2), Math.Round(gains + losses, 2), Math.Round(fees, 2),
                curSales.Count));
        }

        var notes = new List<string>
        {
            $"Dividends are estimated: shares held {EntitlementWeekdays} weekdays before each record date × the announced amount per share. Check them against your CDS statements.",
            $"Withholding tax is worked out at {_taxRate:P0} of the gross dividend; the company deducts the actual amount.",
            "Realized gains are after brokerage fees, using your average buy price.",
        };
        var firstEntry = ledger.Count > 0 ? ColomboDate(ledger[0].ExecutedAt) : (DateOnly?)null;
        if (firstEntry is { } first && first > from)
            notes.Add($"Your portfolio records start on {first:d MMM yyyy}; dividends and sales before that aren't included.");

        return new IncomeReport
        {
            Label = label,
            Basis = basis,
            From = from,
            To = to,
            DividendTaxRate = _taxRate,
            Totals = totals,
            Dividends = dividends,
            Sales = sales,
            Notes = notes,
        };
    }

    /// <summary>The report as CSV: a dividends section, a sales section and the totals.</summary>
    public static string ToCsv(IncomeReport r)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        string Q(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        string N(decimal v) => v.ToString("0.########", inv);

        sb.AppendLine($"Income report {Q(r.Label)},{r.From:yyyy-MM-dd},{r.To:yyyy-MM-dd}");
        sb.AppendLine();
        sb.AppendLine("Dividends");
        sb.AppendLine("Portfolio,Symbol,Company,Record date,Payment date,Shares,Per share (LKR),Gross (LKR),Tax withheld (LKR),Net (LKR)");
        foreach (var d in r.Dividends)
            sb.AppendLine(string.Join(',', Q(d.Portfolio), d.Symbol, Q(d.Company), d.RecordDate.ToString("yyyy-MM-dd", inv),
                d.PaymentDate?.ToString("yyyy-MM-dd", inv) ?? "", N(d.Shares), N(d.PerShare), N(d.Gross), N(d.TaxWithheld), N(d.Net)));

        sb.AppendLine();
        sb.AppendLine("Sales");
        sb.AppendLine("Portfolio,Currency,Date,Symbol,Quantity,Price,Fees,Proceeds,Realized P/L");
        foreach (var s in r.Sales)
            sb.AppendLine(string.Join(',', Q(s.Portfolio), s.Currency, (s.Date + ColomboTime.Offset).ToString("yyyy-MM-dd", inv), s.Symbol,
                N(s.Quantity), N(s.Price), N(s.Fees), N(s.Proceeds), N(s.RealizedProfitLoss)));

        sb.AppendLine();
        sb.AppendLine("Totals");
        sb.AppendLine("Currency,Dividends gross,Dividend tax,Dividends net,Realized gains,Realized losses,Net realized,Fees paid,Sales");
        foreach (var t in r.Totals)
            sb.AppendLine(string.Join(',', t.Currency, N(t.DividendsGross), N(t.DividendTax), N(t.DividendsNet),
                N(t.RealizedGains), N(t.RealizedLosses), N(t.NetRealized), N(t.FeesPaid), t.Sales.ToString(inv)));

        sb.AppendLine();
        foreach (var note in r.Notes) sb.AppendLine(Q(note));
        return sb.ToString();
    }
}
