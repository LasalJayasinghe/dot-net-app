using System.Text.Json;
using dotnetApp.Application.Interface;
using dotnetApp.Application.Services.Fundamentals;
using dotnetApp.Domain.Common;
using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace dotnetApp.Application.Services.Screens;

/// <summary>
/// Screens every CSE stock on price, valuation and size figures the app already stores (no cse.lk
/// calls), and checks saved screens once per trading day for stocks that newly match.
/// </summary>
public class StockScreenService
{
    private const string UniverseCacheKey = "screen-universe";
    private static readonly TimeSpan UniverseTtl = TimeSpan.FromMinutes(10);

    /// <summary>At most this many symbols are named in one alert; the rest are counted.</summary>
    private const int MaxSymbolsInAlert = 10;

    private readonly AppDbContext _db;
    private readonly StockService _stocks;
    private readonly CseFundamentalsService _fundamentals;
    private readonly IMemoryCache _cache;
    private readonly TelegramService _telegram;
    private readonly IPushNotificationService _push;
    private readonly ILogger<StockScreenService> _logger;

    public StockScreenService(
        AppDbContext db,
        StockService stocks,
        CseFundamentalsService fundamentals,
        IMemoryCache cache,
        TelegramService telegram,
        IPushNotificationService push,
        ILogger<StockScreenService> logger)
    {
        _db = db;
        _stocks = stocks;
        _fundamentals = fundamentals;
        _cache = cache;
        _telegram = telegram;
        _push = push;
        _logger = logger;
    }

    /// <summary>Every CSE stock with a price and its screening figures (cached 10 minutes).</summary>
    public async Task<IReadOnlyList<ScreenRow>> GetUniverseAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(UniverseCacheKey, out IReadOnlyList<ScreenRow>? cached) && cached != null) return cached;

        var stocks = await _db.Stocks.AsNoTracking().Where(s => s.Price > 0).ToListAsync(ct);
        var symbols = stocks.Select(s => s.Symbol).ToList();

        var board = _stocks.GetCachedBoard()?.Rows
            .GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var valuation = await _fundamentals.GetValuationInputsAsync(symbols, ct);

        // Dividends with a record date in the last 12 months, per share, by base code.
        var today = ColomboTime.Today;
        var yearAgo = today.AddYears(-1);
        var dps = await _db.Dividends.AsNoTracking()
            .Where(d => d.RecordDate > yearAgo && d.RecordDate <= today)
            .GroupBy(d => d.BaseSymbol)
            .Select(g => new { g.Key, Total = g.Sum(d => d.VotingDivPerShare) })
            .ToDictionaryAsync(x => x.Key, x => x.Total, StringComparer.OrdinalIgnoreCase, ct);

        // Latest debt-to-equity read from the interim reports.
        var leverage = (await _db.CseFinancialReports.AsNoTracking()
                .Where(r => r.DebtToEquity != null && r.Error == null)
                .Select(r => new { r.Symbol, r.PeriodEnd, r.DebtToEquity })
                .ToListAsync(ct))
            .GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.PeriodEnd).First().DebtToEquity,
                StringComparer.OrdinalIgnoreCase);

        // 52-week high from the stored daily history.
        var since = DateOnly.FromDateTime(today).AddDays(-365);
        var high52 = await _db.CsePriceDaily.AsNoTracking()
            .Where(p => p.TradeDate >= since)
            .GroupBy(p => p.Symbol)
            .Select(g => new { g.Key, High = g.Max(p => p.High) })
            .ToDictionaryAsync(x => x.Key, x => x.High, StringComparer.OrdinalIgnoreCase, ct);

        var rows = new List<ScreenRow>(stocks.Count);
        foreach (var s in stocks)
        {
            var price = s.Price;
            valuation.TryGetValue(s.Symbol, out var v);
            dps.TryGetValue(CseSymbols.BaseOf(s.Symbol), out var dividends);
            leverage.TryGetValue(s.Symbol, out var debtToEquity);
            high52.TryGetValue(s.Symbol, out var high);
            var b = board?.GetValueOrDefault(s.Symbol);

            // Today's high counts too, so a stock at a fresh high reads 0%.
            var yearHigh = Math.Max(high, s.High);

            rows.Add(new ScreenRow
            {
                Symbol = s.Symbol,
                Name = s.Name,
                Price = price,
                ChangePercent = Math.Round(s.PercentageChange, 2),
                PriceToEarnings = v.EpsTtm is > 0 ? Math.Round(price / v.EpsTtm.Value, 2) : null,
                PriceToBook = v.Nav is > 0 ? Math.Round(price / v.Nav.Value, 2) : null,
                DividendYield = Math.Round(dividends / price * 100, 2),
                Roe = v.EpsTtm is { } eps && v.Nav is > 0 ? Math.Round(eps / v.Nav.Value * 100, 2) : null,
                DebtToEquity = debtToEquity is { } de ? Math.Round(de, 2) : null,
                MarketCapMn = b is { MarketCap: > 0 } ? Math.Round(b.MarketCap / 1_000_000m, 1) : null,
                TurnoverMn = b != null ? Math.Round(b.Turnover / 1_000_000m, 2) : null,
                BelowHigh52Percent = yearHigh > 0 ? Math.Round((yearHigh - price) / yearHigh * 100, 2) : null,
            });
        }

        _cache.Set(UniverseCacheKey, (IReadOnlyList<ScreenRow>)rows, UniverseTtl);
        return rows;
    }

    /// <summary>The stocks that pass every filter, by symbol.</summary>
    public async Task<List<ScreenRow>> RunAsync(IReadOnlyCollection<ScreenCriterion> criteria, CancellationToken ct = default)
    {
        var universe = await GetUniverseAsync(ct);
        return universe
            .Where(r => ScreenCriteria.Matches(r, criteria))
            .OrderBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The daily check for screens with alerts on: compares today's matches with the last check's and
    /// notifies about stocks that newly match. The first check only records a baseline.
    /// </summary>
    public async Task EvaluateAlertsAsync(CancellationToken ct)
    {
        var todayStartUtc = ColomboTime.Today - ColomboTime.Offset;
        var screens = await _db.StockScreens
            .Where(s => s.AlertOnNewMatches && (s.LastEvaluatedAt == null || s.LastEvaluatedAt < todayStartUtc))
            .ToListAsync(ct);
        if (screens.Count == 0) return;

        var userIds = screens.Select(s => s.UserId).Distinct().ToList();
        var profiles = await _db.Profiles.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId))
            .ToDictionaryAsync(p => p.UserId, ct);

        foreach (var screen in screens)
        {
            var criteria = ScreenCriteria.Deserialize(screen.CriteriaJson);
            var matches = (await RunAsync(criteria, ct)).Select(r => r.Symbol).ToList();
            var previous = screen.LastMatchesJson == null
                ? null
                : JsonSerializer.Deserialize<List<string>>(screen.LastMatchesJson) ?? new List<string>();

            screen.LastMatchesJson = JsonSerializer.Serialize(matches);
            screen.LastEvaluatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            if (previous == null) continue; // baseline
            var added = ScreenCriteria.NewMatches(matches, previous);
            if (added.Count == 0) continue;

            try
            {
                await NotifyAsync(screen, added, profiles.GetValueOrDefault(screen.UserId), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Screen {ScreenId} alert not delivered.", screen.Id);
            }
        }
    }

    private async Task NotifyAsync(StockScreen screen, List<string> added, Profile? profile, CancellationToken ct)
    {
        var names = added.Take(MaxSymbolsInAlert).Select(CseSymbols.BaseOf).ToList();
        var list = string.Join(", ", names) + (added.Count > names.Count ? $" and {added.Count - names.Count} more" : "");
        var title = $"\"{screen.Name}\": {added.Count} new {(added.Count == 1 ? "match" : "matches")}";
        var body = $"Now matching your screen: {list}.";

        if (profile != null && long.TryParse(profile.TelegramId, out var chatId) && chatId != 0)
            await _telegram.SendMessageAsync(chatId, $"{title}\n{body}");

        await _push.SendToUserAsync(screen.UserId, title, body, new Dictionary<string, object?>
        {
            // The app opens the screen's results for "screen-match".
            ["type"] = "screen-match",
            ["screenId"] = screen.Id,
            ["symbols"] = added,
        }, ct);
    }
}
