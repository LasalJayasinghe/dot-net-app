using System.Globalization;
using System.Text.Json;
using dotnetApp.Application.Interface;
using dotnetApp.Domain.Common;
using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Application.Services.HoldingAlerts;

/// <summary>
/// "Smarter alerts": watches every holding of every user who switched the feature on and notifies
/// (Telegram + push) about big daily moves, volume spikes, 52-week highs/lows, new dividends and
/// news that mentions the holding. Each event is recorded in <c>HoldingAlertEvents</c>, which both
/// feeds the dashboard and stops the same event notifying twice.
/// </summary>
public class HoldingAlertService
{
    /// <summary>Dividends and news older than this are never sent, even right after switching on.</summary>
    private static readonly TimeSpan MaxEventAge = TimeSpan.FromHours(24);

    private readonly AppDbContext _db;
    private readonly StockService _stocks;
    private readonly BinanceService _binance;
    private readonly TelegramService _telegram;
    private readonly IPushNotificationService _push;
    private readonly ILogger<HoldingAlertService> _logger;

    public HoldingAlertService(
        AppDbContext db,
        StockService stocks,
        BinanceService binance,
        TelegramService telegram,
        IPushNotificationService push,
        ILogger<HoldingAlertService> logger)
    {
        _db = db;
        _stocks = stocks;
        _binance = binance;
        _telegram = telegram;
        _push = push;
        _logger = logger;
    }

    /// <summary>Something to notify, before it is de-duplicated and sent.</summary>
    private sealed record Candidate(string Symbol, HoldingAlertKind Kind, string DedupeKey, string Title, string Body);

    /// <summary>One pass over every enabled user. <paramref name="cseOpen"/> gates the CSE price checks.</summary>
    public async Task EvaluateAsync(bool cseOpen, CancellationToken ct)
    {
        var settingsList = await _db.HoldingAlertSettings
            .AsNoTracking()
            .Where(s => s.Enabled)
            .ToListAsync(ct);
        if (settingsList.Count == 0) return;

        var userIds = settingsList.Select(s => s.UserId).ToList();

        var holdings = await _db.PortfolioHoldings
            .AsNoTracking()
            .Where(h => userIds.Contains(h.Portfolio.UserId) && h.Quantity > 0)
            .Select(h => new { h.Portfolio.UserId, h.Symbol, h.AssetType })
            .ToListAsync(ct);
        if (holdings.Count == 0) return;

        var byUser = holdings
            .GroupBy(h => h.UserId)
            .ToDictionary(g => g.Key, g => g
                .Select(h => (Symbol: h.Symbol.Trim().ToUpperInvariant(), h.AssetType))
                .Distinct()
                .ToList());

        var stockSymbols = holdings.Where(h => h.AssetType == AssetType.Stock)
            .Select(h => h.Symbol.Trim().ToUpperInvariant()).Distinct().ToList();

        // Shared market facts, computed once per pass for every user.
        var market = await LoadMarketFactsAsync(stockSymbols, cseOpen, ct);
        var news = await LoadRecentNewsAsync(settingsList, ct);
        var dividends = await LoadRecentDividendsAsync(settingsList, stockSymbols, ct);

        var profiles = await _db.Profiles.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId))
            .ToDictionaryAsync(p => p.UserId, ct);

        var today = ColomboTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        foreach (var settings in settingsList)
        {
            if (!byUser.TryGetValue(settings.UserId, out var userHoldings)) continue;

            var candidates = new List<Candidate>();
            foreach (var (symbol, assetType) in userHoldings)
            {
                candidates.AddRange(PriceCandidates(settings, symbol, assetType, market, today));
                if (assetType == AssetType.Stock)
                    candidates.AddRange(DividendCandidates(settings, symbol, dividends));
                candidates.AddRange(NewsCandidates(settings, symbol, news));
            }

            if (candidates.Count == 0) continue;
            profiles.TryGetValue(settings.UserId, out var profile);
            await DeliverAsync(settings.UserId, profile, candidates, ct);
        }
    }

    // ── Market facts ─────────────────────────────────────────────────────────

    private sealed class MarketFacts
    {
        public bool CseOpen { get; init; }
        public Dictionary<string, Stock> Stocks { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, dotnetApp.Application.Dtos.StockActivityDto> Activity { get; init; }
            = new Dictionary<string, dotnetApp.Application.Dtos.StockActivityDto>();
        public Dictionary<string, List<CsePriceDaily>> History { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<MarketFacts> LoadMarketFactsAsync(List<string> stockSymbols, bool cseOpen, CancellationToken ct)
    {
        if (!cseOpen || stockSymbols.Count == 0) return new MarketFacts { CseOpen = cseOpen };

        var stocks = await _db.Stocks.AsNoTracking()
            .Where(s => stockSymbols.Contains(s.Symbol))
            .ToDictionaryAsync(s => s.Symbol, StringComparer.OrdinalIgnoreCase, ct);

        // A year of daily rows before today, for the volume baseline and the 52-week range.
        var todayDate = DateOnly.FromDateTime(ColomboTime.Today);
        var since = todayDate.AddDays(-365);
        var history = (await _db.CsePriceDaily.AsNoTracking()
                .Where(p => stockSymbols.Contains(p.Symbol) && p.TradeDate >= since && p.TradeDate < todayDate)
                .ToListAsync(ct))
            .GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.TradeDate).ToList(), StringComparer.OrdinalIgnoreCase);

        return new MarketFacts
        {
            CseOpen = true,
            Stocks = stocks,
            Activity = _stocks.GetCachedActivity() ?? new Dictionary<string, dotnetApp.Application.Dtos.StockActivityDto>(),
            History = history,
        };
    }

    private IEnumerable<Candidate> PriceCandidates(
        HoldingAlertSettings settings, string symbol, AssetType assetType, MarketFacts market, string today)
    {
        if (assetType == AssetType.Crypto)
        {
            var ticker = _binance.GetTicker(symbol);
            if (ticker == null || settings.PercentMoveThreshold is not { } cryptoThreshold) yield break;
            if (HoldingSignals.IsPercentMove(ticker.PriceChangePercent, cryptoThreshold))
            {
                var up = ticker.PriceChangePercent > 0;
                yield return new Candidate(symbol, HoldingAlertKind.PercentMove, $"{today}:{(up ? "up" : "down")}",
                    $"{symbol} {(up ? "up" : "down")} {Math.Abs(ticker.PriceChangePercent):0.0}% in 24h",
                    $"{symbol} is at {ticker.LastPrice.ToString("0.####", CultureInfo.InvariantCulture)} USDT, " +
                    $"{(up ? "up" : "down")} {Math.Abs(ticker.PriceChangePercent):0.0}% over 24 hours. You hold it.");
            }
            yield break;
        }

        if (assetType != AssetType.Stock || !market.CseOpen) yield break;
        if (!market.Stocks.TryGetValue(symbol, out var stock) || stock.Price <= 0) yield break;

        var label = CseSymbols.BaseOf(symbol);

        if (settings.PercentMoveThreshold is { } threshold &&
            HoldingSignals.IsPercentMove(stock.PercentageChange, threshold))
        {
            var up = stock.PercentageChange > 0;
            yield return new Candidate(symbol, HoldingAlertKind.PercentMove, $"{today}:{(up ? "up" : "down")}",
                $"{label} {(up ? "up" : "down")} {Math.Abs(stock.PercentageChange):0.0}% today",
                $"{stock.Name} is at LKR {stock.Price:N2}, {(up ? "up" : "down")} {Math.Abs(stock.PercentageChange):0.0}% from " +
                $"yesterday's close of LKR {stock.PreviousClose:N2}. You hold it.");
        }

        market.History.TryGetValue(symbol, out var history);
        history ??= new List<CsePriceDaily>();

        if (settings.VolumeSpikeMultiplier is { } multiplier &&
            market.Activity.TryGetValue(symbol, out var activity))
        {
            var multiple = HoldingSignals.VolumeSpikeMultiple(
                activity.ShareVolume, history.Select(h => h.ShareVolume).ToList(), multiplier);
            if (multiple is { } m)
            {
                yield return new Candidate(symbol, HoldingAlertKind.VolumeSpike, today,
                    $"{label} volume {m:0.0}x normal",
                    $"{activity.ShareVolume:N0} {label} shares have traded today, {m:0.0} times the " +
                    $"{HoldingSignals.VolumeBaselineDays}-day average. Price LKR {stock.Price:N2} " +
                    $"({stock.PercentageChange:+0.0;-0.0;0.0}%).");
            }
        }

        if (settings.FiftyTwoWeekBreaks)
        {
            var dayHigh = stock.High > 0 ? stock.High : stock.Price;
            var dayLow = stock.Low > 0 ? stock.Low : stock.Price;
            var direction = HoldingSignals.FiftyTwoWeekBreak(dayHigh, dayLow,
                history.Select(h => h.High).ToList(), history.Select(h => h.Low).ToList());

            if (direction > 0)
            {
                yield return new Candidate(symbol, HoldingAlertKind.FiftyTwoWeekHigh, today,
                    $"{label} at a 52-week high",
                    $"{stock.Name} traded at LKR {dayHigh:N2} today, above its 52-week high of " +
                    $"LKR {history.Max(h => h.High):N2}.");
            }
            else if (direction < 0)
            {
                yield return new Candidate(symbol, HoldingAlertKind.FiftyTwoWeekLow, today,
                    $"{label} at a 52-week low",
                    $"{stock.Name} traded at LKR {dayLow:N2} today, below its 52-week low of " +
                    $"LKR {history.Where(h => h.Low > 0).Min(h => h.Low):N2}.");
            }
        }
    }

    // ── Dividends ────────────────────────────────────────────────────────────

    private async Task<List<Dividend>> LoadRecentDividendsAsync(
        List<HoldingAlertSettings> settingsList, List<string> stockSymbols, CancellationToken ct)
    {
        if (!settingsList.Any(s => s.NewDividends) || stockSymbols.Count == 0) return new List<Dividend>();

        var bases = stockSymbols.Select(CseSymbols.BaseOf).Distinct().ToList();
        var since = DateTime.UtcNow - MaxEventAge;
        return await _db.Dividends.AsNoTracking()
            .Where(d => bases.Contains(d.BaseSymbol) && d.CreatedAt >= since)
            .ToListAsync(ct);
    }

    private static IEnumerable<Candidate> DividendCandidates(
        HoldingAlertSettings settings, string symbol, List<Dividend> dividends)
    {
        if (!settings.NewDividends) yield break;

        var baseSymbol = CseSymbols.BaseOf(symbol);
        foreach (var d in dividends.Where(d => d.BaseSymbol == baseSymbol && IsAfterEnabled(settings, d.CreatedAt)))
        {
            var perShare = d.VotingDivPerShare > 0 ? d.VotingDivPerShare : d.NonVotingDivPerShare;
            var payment = d.PaymentDate is { } p ? $" Payment on {p:dd MMM yyyy}." : string.Empty;
            yield return new Candidate(symbol, HoldingAlertKind.Dividend, $"div:{d.CseAnnouncementId}",
                $"{baseSymbol} declared a dividend",
                $"{d.CompanyName} announced LKR {perShare:0.####} a share. Record date {d.RecordDate:dd MMM yyyy}.{payment}");
        }
    }

    // ── News ─────────────────────────────────────────────────────────────────

    private sealed record RecentNews(NewsArticle Article, List<string> Tickers);

    private async Task<List<RecentNews>> LoadRecentNewsAsync(List<HoldingAlertSettings> settingsList, CancellationToken ct)
    {
        var newsUsers = settingsList.Where(s => s.HoldingNews).ToList();
        if (newsUsers.Count == 0) return new List<RecentNews>();

        var minImportance = newsUsers.Min(s => s.MinNewsImportance);
        var since = DateTime.UtcNow - MaxEventAge;

        var articles = await _db.NewsArticles.AsNoTracking()
            .Where(n => n.IsModelValidated && n.IsRelevant && n.ImportanceScore >= minImportance && n.CreatedAt >= since)
            .ToListAsync(ct);

        var result = new List<RecentNews>();
        foreach (var article in articles)
        {
            List<string> tickers;
            try
            {
                tickers = JsonSerializer.Deserialize<List<string>>(article.MentionedTickersJson) ?? new List<string>();
            }
            catch (JsonException)
            {
                continue;
            }
            if (tickers.Count > 0) result.Add(new RecentNews(article, tickers));
        }
        return result;
    }

    private static IEnumerable<Candidate> NewsCandidates(HoldingAlertSettings settings, string symbol, List<RecentNews> news)
    {
        if (!settings.HoldingNews) yield break;

        foreach (var item in news)
        {
            var a = item.Article;
            if (a.ImportanceScore < settings.MinNewsImportance || !IsAfterEnabled(settings, a.CreatedAt)) continue;
            if (!HoldingSignals.MentionsSymbol(item.Tickers, symbol)) continue;

            var label = symbol.Contains('.') ? CseSymbols.BaseOf(symbol) : symbol;
            var sentiment = string.IsNullOrWhiteSpace(a.Sentiment) ? string.Empty : $" ({a.Sentiment.ToLowerInvariant()})";
            yield return new Candidate(symbol, HoldingAlertKind.News, $"news:{a.Id}",
                Truncate($"News on {label}{sentiment}", 200),
                Truncate($"{a.Title} — {a.Source}", 1000));
        }
    }

    private static bool IsAfterEnabled(HoldingAlertSettings settings, DateTime createdAt) =>
        settings.EnabledAt is not { } enabledAt || createdAt >= enabledAt;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // ── Delivery ─────────────────────────────────────────────────────────────

    private async Task DeliverAsync(string userId, Profile? profile, List<Candidate> candidates, CancellationToken ct)
    {
        // Drop what was already sent. The unique index is the real guard; this keeps the common
        // case (nothing new) to one read.
        var symbols = candidates.Select(c => c.Symbol).Distinct().ToList();
        var keys = candidates.Select(c => c.DedupeKey).Distinct().ToList();
        var sent = (await _db.HoldingAlertEvents.AsNoTracking()
                .Where(e => e.UserId == userId && symbols.Contains(e.Symbol) && keys.Contains(e.DedupeKey))
                .Select(e => new { e.Symbol, e.Kind, e.DedupeKey })
                .ToListAsync(ct))
            .Select(e => (e.Symbol, e.Kind, e.DedupeKey))
            .ToHashSet();

        long chatId = 0;
        var hasTelegram = profile != null && long.TryParse(profile.TelegramId, out chatId) && chatId != 0;

        foreach (var c in candidates.DistinctBy(c => (c.Symbol, c.Kind, c.DedupeKey)))
        {
            if (sent.Contains((c.Symbol, c.Kind, c.DedupeKey))) continue;

            // Record first: if two passes overlap, only the one whose insert wins sends.
            var evt = new HoldingAlertEvent
            {
                UserId = userId,
                Symbol = c.Symbol,
                Kind = c.Kind,
                DedupeKey = c.DedupeKey,
                Title = Truncate(c.Title, 200),
                Body = Truncate(c.Body, 1000),
                SentAt = DateTime.UtcNow,
            };
            _db.HoldingAlertEvents.Add(evt);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                _db.Entry(evt).State = EntityState.Detached;
                continue;
            }

            try
            {
                if (hasTelegram)
                    await _telegram.SendMessageAsync(chatId, $"{c.Title}\n{c.Body}");

                await _push.SendToUserAsync(userId, c.Title, c.Body, new Dictionary<string, object?>
                {
                    // The mobile app deep-links "holding-alert" to the holding's page.
                    ["type"] = "holding-alert",
                    ["kind"] = c.Kind.ToString(),
                    ["symbol"] = c.Symbol,
                    ["eventId"] = evt.Id,
                }, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Holding alert {Kind} for {Symbol} recorded but not delivered.", c.Kind, c.Symbol);
            }
        }
    }
}
