using System.Text.Json;
using dotnetApp.Application.Interface;
using dotnetApp.Application.Services.Assets;
using dotnetApp.Application.Services.HoldingAlerts;
using dotnetApp.Domain.Common;
using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Application.Services.Briefing;

/// <summary>
/// Builds and sends the morning portfolio briefing: net worth and the last session's change, the
/// biggest moves among holdings, dividends coming up on held stocks, news that names a holding and
/// how many holding alerts went out. <see cref="Jobs.DailyBriefingJob"/> sends it at each user's time.
/// </summary>
public class DailyBriefingService
{
    private const int MoverCount = 5;
    private const int NewsCount = 3;
    private const int DividendWindowDays = 14;
    private const int MinNewsImportance = 5;

    /// <summary>A briefing whose time was missed (e.g. during a restart) still goes out within this window.</summary>
    public static readonly TimeSpan LateWindow = TimeSpan.FromHours(3);

    private readonly AppDbContext _db;
    private readonly DashboardService _dashboard;
    private readonly TelegramService _telegram;
    private readonly IPushNotificationService _push;
    private readonly ILogger<DailyBriefingService> _logger;

    public DailyBriefingService(
        AppDbContext db,
        DashboardService dashboard,
        TelegramService telegram,
        IPushNotificationService push,
        ILogger<DailyBriefingService> logger)
    {
        _db = db;
        _dashboard = dashboard;
        _telegram = telegram;
        _push = push;
        _logger = logger;
    }

    /// <summary>
    /// Whether a briefing should go out at <paramref name="colomboNow"/>: switched on, the send time
    /// has passed today (by less than <see cref="LateWindow"/>), not sent today, and not a skipped weekend.
    /// </summary>
    public static bool IsDue(DailyBriefingSettings s, DateTime colomboNow)
    {
        if (!s.Enabled) return false;

        var today = DateOnly.FromDateTime(colomboNow);
        if (s.LastSentOn == today) return false;
        if (s.WeekdaysOnly && colomboNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;

        var sendAt = colomboNow.Date + s.SendAt.ToTimeSpan();
        return colomboNow >= sendAt && colomboNow - sendAt < LateWindow;
    }

    public async Task<DailyBriefing> BuildAsync(string userId, CancellationToken ct = default)
    {
        var overview = await _dashboard.GetOverviewAsync(userId, ct);
        var today = ColomboTime.Today;

        var movers = overview.Movers
            .Take(MoverCount)
            .Select(m => new BriefingMover(m.Symbol, m.Name, m.DayChangePercent, m.DayProfitLossLkr))
            .ToList();

        // Dividends: record date in the next two weeks, on stocks the user holds.
        var heldBases = overview.HeldStockSymbols.Select(CseSymbols.BaseOf).Distinct().ToList();
        var until = today.AddDays(DividendWindowDays);
        var dividends = heldBases.Count == 0
            ? new List<BriefingDividend>()
            : (await _db.Dividends.AsNoTracking()
                    .Where(d => heldBases.Contains(d.BaseSymbol) && d.RecordDate >= today && d.RecordDate <= until)
                    .OrderBy(d => d.RecordDate)
                    .ToListAsync(ct))
                .Select(d => new BriefingDividend(
                    d.BaseSymbol, d.CompanyName,
                    d.VotingDivPerShare > 0 ? d.VotingDivPerShare : d.NonVotingDivPerShare,
                    d.RecordDate, d.PaymentDate))
                .ToList();

        // News from the last day that names a holding, most important first.
        var heldSymbols = await _db.PortfolioHoldings.AsNoTracking()
            .Where(h => h.Portfolio.UserId == userId && h.Quantity > 0)
            .Select(h => h.Symbol)
            .Distinct()
            .ToListAsync(ct);
        var news = await LoadNewsAsync(heldSymbols, ct);

        var since = DateTime.UtcNow.AddHours(-24);
        var alertCount = await _db.HoldingAlertEvents.AsNoTracking()
            .CountAsync(e => e.UserId == userId && e.SentAt >= since, ct);

        return new DailyBriefing
        {
            Date = DateOnly.FromDateTime(today),
            HoldingCount = overview.HoldingCount,
            NetWorthLkr = overview.NetWorth.TotalNetWorthLkr,
            DayProfitLossLkr = overview.NetWorth.TodayProfitLossLkr,
            DayProfitLossPercent = overview.NetWorth.TodayProfitLossPercent,
            Movers = movers,
            Dividends = dividends,
            News = news,
            HoldingAlertsLast24h = alertCount,
        };
    }

    private async Task<List<BriefingNews>> LoadNewsAsync(List<string> heldSymbols, CancellationToken ct)
    {
        if (heldSymbols.Count == 0) return new List<BriefingNews>();

        var since = DateTime.UtcNow.AddHours(-24);
        var articles = await _db.NewsArticles.AsNoTracking()
            .Where(n => n.IsModelValidated && n.IsRelevant && n.ImportanceScore >= MinNewsImportance && n.PublishedAt >= since)
            .OrderByDescending(n => n.ImportanceScore)
            .ThenByDescending(n => n.PublishedAt)
            .Take(200)
            .ToListAsync(ct);

        var result = new List<BriefingNews>();
        foreach (var a in articles)
        {
            List<string> tickers;
            try { tickers = JsonSerializer.Deserialize<List<string>>(a.MentionedTickersJson) ?? new(); }
            catch (JsonException) { continue; }

            var match = heldSymbols.FirstOrDefault(s => HoldingSignals.MentionsSymbol(tickers, s));
            if (match == null) continue;

            result.Add(new BriefingNews(match, a.Title, a.Source, a.Sentiment, a.ImportanceScore));
            if (result.Count == NewsCount) break;
        }
        return result;
    }

    /// <summary>Builds and sends the briefing on the channels the settings allow. Returns false if nothing was sent.</summary>
    public async Task<bool> SendAsync(DailyBriefingSettings settings, CancellationToken ct = default)
    {
        var briefing = await BuildAsync(settings.UserId, ct);
        var sent = false;

        if (settings.ViaTelegram)
        {
            var profile = await _db.Profiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == settings.UserId, ct);
            if (profile != null && long.TryParse(profile.TelegramId, out var chatId) && chatId != 0)
                sent |= await _telegram.SendMessageAsync(chatId, briefing.ToText());
        }

        if (settings.ViaPush)
        {
            var devices = await _push.SendToUserAsync(settings.UserId, briefing.PushTitle, briefing.ToPushBody(),
                new Dictionary<string, object?>
                {
                    // The mobile app opens the dashboard for "daily-briefing".
                    ["type"] = "daily-briefing",
                    ["date"] = briefing.Date.ToString("yyyy-MM-dd"),
                }, ct);
            sent |= devices > 0;
        }

        if (!sent)
            _logger.LogInformation("Daily briefing for {UserId} had no channel to go to (no Telegram link or device).", settings.UserId);
        return sent;
    }
}
