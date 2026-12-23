using System.Globalization;
using System.Text;

namespace dotnetApp.Application.Services.Briefing;

public sealed record BriefingMover(string Symbol, string? Name, decimal ChangePercent, decimal ProfitLossLkr);

public sealed record BriefingDividend(
    string Symbol, string CompanyName, decimal PerShare, DateTime RecordDate, DateTime? PaymentDate);

public sealed record BriefingNews(string Symbol, string Title, string Source, string Sentiment, int Importance);

/// <summary>Everything in one morning briefing, before it is rendered for a channel.</summary>
public sealed class DailyBriefing
{
    public DateOnly Date { get; init; }
    public int HoldingCount { get; init; }
    public decimal NetWorthLkr { get; init; }
    /// <summary>Change over the last session (CSE) / 24 hours (crypto), in LKR.</summary>
    public decimal DayProfitLossLkr { get; init; }
    public decimal DayProfitLossPercent { get; init; }
    public IReadOnlyList<BriefingMover> Movers { get; init; } = Array.Empty<BriefingMover>();
    public IReadOnlyList<BriefingDividend> Dividends { get; init; } = Array.Empty<BriefingDividend>();
    public IReadOnlyList<BriefingNews> News { get; init; } = Array.Empty<BriefingNews>();
    /// <summary>Holding alerts sent in the last 24 hours.</summary>
    public int HoldingAlertsLast24h { get; init; }

    private static readonly CultureInfo Num = CultureInfo.GetCultureInfo("en-US");

    private static string Lkr(decimal v) => "LKR " + v.ToString("N0", Num);
    private static string Signed(decimal v, string format) => (v >= 0 ? "+" : "−") + Math.Abs(v).ToString(format, Num);

    /// <summary>Push notification title.</summary>
    public string PushTitle => $"Morning briefing · {Date.ToString("ddd d MMM", CultureInfo.InvariantCulture)}";

    /// <summary>One or two short sentences for a push notification.</summary>
    public string ToPushBody()
    {
        if (HoldingCount == 0) return "No holdings yet. Add a portfolio to get a daily summary.";

        var sb = new StringBuilder();
        sb.Append($"Net worth {Lkr(NetWorthLkr)} ({Signed(DayProfitLossPercent, "0.0")}% last session).");
        if (Movers.Count > 0)
        {
            var top = Movers[0];
            sb.Append($" Biggest move: {Label(top.Symbol)} {Signed(top.ChangePercent, "0.0")}%.");
        }
        var extras = new List<string>();
        if (Dividends.Count > 0) extras.Add(Dividends.Count == 1 ? "1 dividend coming" : $"{Dividends.Count} dividends coming");
        if (News.Count > 0) extras.Add(News.Count == 1 ? "1 news item" : $"{News.Count} news items");
        if (extras.Count > 0) sb.Append(' ').Append(string.Join(", ", extras)).Append('.');
        return sb.ToString();
    }

    /// <summary>The full briefing as plain text (Telegram sends it without markup).</summary>
    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"☀️ Morning briefing · {Date.ToString("dddd d MMMM", CultureInfo.InvariantCulture)}");

        if (HoldingCount == 0)
        {
            sb.AppendLine();
            sb.AppendLine("You have no holdings yet. Add a portfolio in AlertMe to get a daily summary.");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine();
        sb.AppendLine($"Net worth: {Lkr(NetWorthLkr)}");
        sb.AppendLine($"Last session: {Signed(DayProfitLossLkr, "N0")} LKR ({Signed(DayProfitLossPercent, "0.00")}%)");

        if (Movers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Biggest moves");
            foreach (var m in Movers)
                sb.AppendLine($"• {Label(m.Symbol)} {Signed(m.ChangePercent, "0.0")}% ({Signed(m.ProfitLossLkr, "N0")} LKR)");
        }

        if (Dividends.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Dividends coming");
            foreach (var d in Dividends)
            {
                var pay = d.PaymentDate is { } p ? $", paid {p.ToString("d MMM", CultureInfo.InvariantCulture)}" : string.Empty;
                sb.AppendLine($"• {d.Symbol} LKR {d.PerShare.ToString("0.####", Num)}/share, record date " +
                              $"{d.RecordDate.ToString("d MMM", CultureInfo.InvariantCulture)}{pay}");
            }
        }

        if (News.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("News on your holdings");
            foreach (var n in News)
                sb.AppendLine($"• {Label(n.Symbol)}: {n.Title} ({n.Source})");
        }

        if (HoldingAlertsLast24h > 0)
        {
            sb.AppendLine();
            sb.AppendLine(HoldingAlertsLast24h == 1
                ? "1 holding alert went out in the last 24 hours."
                : $"{HoldingAlertsLast24h} holding alerts went out in the last 24 hours.");
        }

        return sb.ToString().TrimEnd();
    }

    private static string Label(string symbol) => symbol.Contains('.') ? CseSymbols.BaseOf(symbol) : symbol;
}
