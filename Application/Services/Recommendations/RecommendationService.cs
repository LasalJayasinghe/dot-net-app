using System.Globalization;
using System.Text.Json;
using dotnetApp.Application.Interface;
using dotnetApp.Application.Services.Fundamentals;
using dotnetApp.Domain.Common;
using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace dotnetApp.Application.Services.Recommendations;

/// <summary>
/// CSE recommendations: after each session it grades the saved picks, then makes new ones (short-term
/// trades, long-term dividend holds, and a review of every user's CSE holdings) from the stored prices,
/// report figures and dividends. Nothing is ever traded; picks are saved so their record can be judged
/// against the ASPI after fees. While the market is open it alerts on saved picks.
/// </summary>
public class RecommendationService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;
    private readonly TelegramService _telegram;
    private readonly IPushNotificationService _push;
    private readonly RecommendationOptions _o;
    private readonly ILogger<RecommendationService> _logger;

    public RecommendationService(
        AppDbContext db,
        TelegramService telegram,
        IPushNotificationService push,
        IOptions<RecommendationOptions> options,
        ILogger<RecommendationService> logger)
    {
        _db = db;
        _telegram = telegram;
        _push = push;
        _o = options.Value;
        _logger = logger;
    }

    public RecommendationOptions Options => _o;

    public sealed record RunResult(DateOnly? SessionDate, bool Ran, int PicksCreated, int ReviewsCreated, int Graded, string Note);

    // ── Session run ──────────────────────────────────────────────────────────

    /// <summary>
    /// Grades and makes picks for the latest recorded session, once per session (or again with
    /// <paramref name="force"/>, which only adds picks and reviews that don't exist yet).
    /// </summary>
    public async Task<RunResult> RunLatestSessionAsync(bool force, CancellationToken ct)
    {
        var calendar = await LoadCalendarAsync(ct);
        if (calendar.Count == 0) return new RunResult(null, false, 0, 0, 0, "No ASPI history stored yet.");
        var session = calendar[^1].Date;

        // Wait until the session's closing prices are recorded for most stocks.
        var rowsToday = await _db.CsePriceDaily.CountAsync(p => p.TradeDate == session, ct);
        var previous = calendar.Count > 1 ? calendar[^2].Date : session;
        var rowsBefore = previous == session ? 0 : await _db.CsePriceDaily.CountAsync(p => p.TradeDate == previous, ct);
        if (rowsToday == 0 || rowsToday < rowsBefore / 2)
            return new RunResult(session, false, 0, 0, 0, "Closing prices for the session aren't recorded yet.");

        var existing = await _db.RecommendationRuns.FirstOrDefaultAsync(r => r.SessionDate == session, ct);
        if (existing != null && !force) return new RunResult(session, false, 0, 0, 0, "Already ran for this session.");

        var market = await LoadMarketAsync(calendar, session, ct);
        var graded = await GradeOpenAsync(market, ct);
        var (picks, reviews, notes) = await GenerateAsync(market, session, ct);

        if (existing == null)
        {
            existing = new RecommendationRun { SessionDate = session };
            _db.RecommendationRuns.Add(existing);
        }
        existing.PicksCreated += picks;
        existing.ReviewsCreated += reviews;
        existing.Graded += graded;
        existing.RuleVersion = _o.RuleVersion;
        existing.Notes = notes;
        existing.RanAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Recommendations for {Session}: {Picks} picks, {Reviews} reviews, {Graded} graded.",
            session, picks, reviews, graded);
        return new RunResult(session, true, picks, reviews, graded, notes);
    }

    private sealed record CalendarDay(DateOnly Date, decimal Close);

    private async Task<List<CalendarDay>> LoadCalendarAsync(CancellationToken ct) =>
        (await _db.CseIndexDaily.AsNoTracking()
            .Where(i => i.IndexCode == "ASPI")
            .OrderBy(i => i.TradeDate)
            .Select(i => new { i.TradeDate, i.Close })
            .ToListAsync(ct))
        .Select(x => new CalendarDay(x.TradeDate, x.Close))
        .ToList();

    private async Task<MarketContext> LoadMarketAsync(List<CalendarDay> calendar, DateOnly session, CancellationToken ct)
    {
        var summary = await _db.CseMarketDaily.AsNoTracking()
            .Where(m => m.TradeDate <= session)
            .OrderByDescending(m => m.TradeDate)
            .FirstOrDefaultAsync(ct);

        var closes = calendar.Select(c => c.Close).ToList();
        var below = closes.Count >= 50 && closes[^1] < closes.Skip(closes.Count - 50).Average();

        return new MarketContext(
            summary?.Per, summary?.Pbv, summary?.DividendYield,
            below,
            calendar.Select(c => c.Date).ToList(),
            calendar.ToDictionary(c => c.Date, c => c.Close));
    }

    // ── Making picks ─────────────────────────────────────────────────────────

    private async Task<(int Picks, int Reviews, string Notes)> GenerateAsync(MarketContext market, DateOnly session, CancellationToken ct)
    {
        var notes = new List<string>();
        var calendar = market.Calendar;
        var since = calendar[Math.Max(0, calendar.Count - 260)];

        var rows = await _db.CsePriceDaily.AsNoTracking()
            .Where(p => p.TradeDate >= since && p.TradeDate <= session && p.Symbol.EndsWith(".N0000"))
            .Select(p => new { p.Symbol, p.TradeDate, p.Open, p.High, p.Low, p.Close, p.ShareVolume, p.Turnover })
            .ToListAsync(ct);
        var bars = rows
            .GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(r => r.TradeDate)
                    .Select(r => new DayBar(r.TradeDate, r.Open, r.High, r.Low, r.Close, r.ShareVolume, r.Turnover))
                    .ToList(),
                StringComparer.OrdinalIgnoreCase);

        var fundamentals = await LoadFundamentalsAsync(ct);
        var (dividends, _, coverageNote) = await LoadDividendRecordsAsync(session, ct);
        if (coverageNote != null) notes.Add(coverageNote);
        var sectors = await _db.CseSecurities.AsNoTracking()
            .Where(s => s.Sector != null)
            .ToDictionaryAsync(s => s.Symbol, s => s.Sector, StringComparer.OrdinalIgnoreCase, ct);

        var analyses = new Dictionary<string, StockAnalysis>(StringComparer.OrdinalIgnoreCase);
        foreach (var (symbol, b) in bars)
        {
            // Only stocks that traded in the session itself get a fresh analysis.
            if (b.Count == 0 || b[^1].Date != session) continue;
            fundamentals.TryGetValue(symbol, out var f);
            dividends.TryGetValue(CseSymbols.BaseOf(symbol), out var d);
            var a = RecommendationRules.Analyze(symbol, b, f, d, market, _o);
            if (a != null) analyses[symbol] = a;
        }

        var aspiToday = market.AspiOn(session);
        var open = await _db.StockRecommendations.AsNoTracking()
            .Where(r => r.Kind != RecommendationKind.HoldingReview
                        && (r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered))
            .Select(r => new { r.Symbol, r.Kind, r.Sector })
            .ToListAsync(ct);
        var todays = await _db.StockRecommendations.AsNoTracking()
            .Where(r => r.SessionDate == session && r.Kind != RecommendationKind.HoldingReview)
            .Select(r => new { r.Symbol, r.Kind })
            .ToListAsync(ct);
        var sectorCounts = open.Where(r => r.Sector != null)
            .GroupBy(r => r.Sector!)
            .ToDictionary(g => g.Key, g => g.Count());

        bool SectorFull(string? sector) =>
            sector != null && sectorCounts.TryGetValue(sector, out var n) && n >= _o.MaxOpenPicksPerSector;
        void CountSector(string? sector)
        {
            if (sector == null) return;
            sectorCounts[sector] = sectorCounts.TryGetValue(sector, out var n) ? n + 1 : 1;
        }

        var created = 0;

        // Short-term trades.
        var tradeLimit = market.AspiBelowSma50 ? Math.Max(1, (_o.MaxTradePicksPerDay + 1) / 2) : _o.MaxTradePicksPerDay;
        var tradesToday = todays.Count(t => t.Kind == RecommendationKind.Trade);
        foreach (var a in analyses.Values.OrderByDescending(a => a.Score))
        {
            if (tradesToday >= tradeLimit) break;
            if (open.Any(r => r.Kind == RecommendationKind.Trade && r.Symbol == a.Symbol)) continue;
            if (todays.Any(r => r.Kind == RecommendationKind.Trade && r.Symbol == a.Symbol)) continue;
            sectors.TryGetValue(a.Symbol, out var sector);
            if (SectorFull(sector)) continue;

            var plan = RecommendationRules.BuildTrade(a, market.AspiBelowSma50, _o, out _);
            if (plan == null) continue;

            _db.StockRecommendations.Add(NewPick(a, RecommendationKind.Trade, plan, sector, session, aspiToday,
                RecommendationRules.AddWeekdays(session, _o.BuyWithinSessions), null));
            CountSector(sector);
            tradesToday++;
            created++;
        }

        // Long-term dividend holds.
        var holdsToday = todays.Count(t => t.Kind == RecommendationKind.LongTermHold);
        var holdFailures = new Dictionary<string, int>();
        foreach (var a in analyses.Values.OrderByDescending(a => a.DividendYield ?? 0m).ThenByDescending(a => a.Score))
        {
            if (holdsToday >= _o.MaxLongTermPicksPerDay) break;
            if (open.Any(r => r.Kind == RecommendationKind.LongTermHold && r.Symbol == a.Symbol)) continue;
            if (todays.Any(r => r.Kind == RecommendationKind.LongTermHold && r.Symbol == a.Symbol)) continue;
            sectors.TryGetValue(a.Symbol, out var sector);
            if (SectorFull(sector)) continue;

            fundamentals.TryGetValue(a.Symbol, out var f);
            dividends.TryGetValue(CseSymbols.BaseOf(a.Symbol), out var d);
            var plan = RecommendationRules.BuildLongTermHold(a, f, d, market, _o, out var whyNot);
            if (plan == null)
            {
                if (whyNot != null && a.DividendYield >= _o.MinDividendYieldPercent)
                    holdFailures[whyNot] = holdFailures.TryGetValue(whyNot, out var n) ? n + 1 : 1;
                continue;
            }

            _db.StockRecommendations.Add(NewPick(a, RecommendationKind.LongTermHold, plan, sector, session, aspiToday,
                RecommendationRules.AddWeekdays(session, _o.HoldBuyWithinSessions), d?.Last12Months));
            CountSector(sector);
            holdsToday++;
            created++;
        }
        if (holdFailures.Count > 0)
            notes.Add("High-yield stocks left out of long-term holds: " +
                      string.Join(", ", holdFailures.Select(kv => $"{kv.Key} ({kv.Value})")));

        // Holding reviews for every user's CSE holdings.
        var reviews = await AddHoldingReviewsAsync(analyses, sectors, session, aspiToday, ct);

        return (created, reviews, string.Join(" ", notes));
    }

    private StockRecommendation NewPick(
        StockAnalysis a, RecommendationKind kind, PickPlan plan, string? sector, DateOnly session,
        decimal? aspi, DateOnly buyBy, decimal? dps)
    {
        var reasons = new List<Reason>(plan.Reasons);
        reasons.AddRange(a.Reasons.Where(r => r.Code is not ("illiquid" or "corporate-action")));
        reasons.Add(new Reason("position-size",
            $"Keep the position under LKR {a.MaxPositionLkr(_o).ToString("#,0", CultureInfo.InvariantCulture)} ({_o.MaxPositionPercentOfTurnover:0}% of average daily turnover)",
            a.MaxPositionLkr(_o)));

        return new StockRecommendation
        {
            SessionDate = session,
            Kind = kind,
            Symbol = a.Symbol,
            Sector = sector,
            PriceAtCreate = a.Close,
            BuyPrice = plan.BuyPrice,
            TargetPrice = plan.TargetPrice,
            StopLoss = plan.StopLoss,
            NetGainAtTargetPercent = plan.NetGainAtTarget,
            NetLossAtStopPercent = plan.NetLossAtStop,
            BuyBy = buyBy,
            Score = a.Score,
            Confidence = RecommendationRules.Confidence(a.Score),
            ReasonsJson = JsonSerializer.Serialize(reasons, Json),
            RuleVersion = _o.RuleVersion,
            DividendPerShareAtCreate = dps,
            AspiAtCreate = aspi,
            Status = RecommendationStatus.Waiting,
        };
    }

    private async Task<int> AddHoldingReviewsAsync(
        Dictionary<string, StockAnalysis> analyses, Dictionary<string, string?> sectors,
        DateOnly session, decimal? aspi, CancellationToken ct)
    {
        var holdings = await _db.PortfolioHoldings.AsNoTracking()
            .Where(h => h.AssetType == AssetType.Stock && h.Quantity > 0)
            .Select(h => new { h.Portfolio.UserId, h.Symbol, h.Quantity, h.AverageBuyPrice })
            .ToListAsync(ct);
        if (holdings.Count == 0) return 0;

        var done = (await _db.StockRecommendations.AsNoTracking()
                .Where(r => r.SessionDate == session && r.Kind == RecommendationKind.HoldingReview)
                .Select(r => new { r.UserId, r.Symbol })
                .ToListAsync(ct))
            .Select(r => (r.UserId, r.Symbol))
            .ToHashSet();

        var count = 0;
        foreach (var g in holdings.GroupBy(h => (h.UserId, Symbol: CseSymbols.ToLookup(h.Symbol))))
        {
            if (done.Contains((g.Key.UserId, g.Key.Symbol))) continue;
            if (!analyses.TryGetValue(g.Key.Symbol, out var a)) continue;

            var qty = g.Sum(h => h.Quantity);
            var avg = qty > 0 ? g.Sum(h => h.Quantity * h.AverageBuyPrice) / qty : 0m;
            var review = RecommendationRules.ReviewHolding(a, avg, _o);
            sectors.TryGetValue(a.Symbol, out var sector);

            _db.StockRecommendations.Add(new StockRecommendation
            {
                SessionDate = session,
                Kind = RecommendationKind.HoldingReview,
                Symbol = a.Symbol,
                UserId = g.Key.UserId,
                Verdict = review.Verdict,
                Sector = sector,
                PriceAtCreate = a.Close,
                TargetPrice = review.TargetPrice,
                StopLoss = review.StopLoss,
                NetGainAtTargetPercent = review.TargetPrice is { } t && avg > 0 ? RecommendationRules.NetReturnPercent(avg, t) : null,
                NetLossAtStopPercent = avg > 0 ? RecommendationRules.NetReturnPercent(avg, review.StopLoss) : null,
                Score = a.Score,
                Confidence = RecommendationRules.Confidence(a.Score),
                ReasonsJson = JsonSerializer.Serialize(review.Reasons, Json),
                RuleVersion = _o.RuleVersion,
                AspiAtCreate = aspi,
                Status = RecommendationStatus.Waiting,
            });
            count++;
        }
        return count;
    }

    private async Task<Dictionary<string, StockFundamentals>> LoadFundamentalsAsync(CancellationToken ct)
    {
        var reports = await _db.CseFinancialReports.AsNoTracking().Where(r => r.Error == null).ToListAsync(ct);
        var result = new Dictionary<string, StockFundamentals>(StringComparer.OrdinalIgnoreCase);
        static bool Trusted(FundamentalStatus s) => s is FundamentalStatus.Verified or FundamentalStatus.Manual;

        foreach (var g in reports.GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = g.OrderByDescending(r => r.PeriodEnd).ThenByDescending(r => r.UploadedAt).ToList();
            var nav = ordered.FirstOrDefault(r => r.NavPerShare is > 0);
            var (eps, epsStatus, _) = CseFundamentalsService.TrailingEps(ordered);
            var lev = ordered.FirstOrDefault(r => r.LiabilitiesToEquity != null);
            result[g.Key] = new StockFundamentals(
                nav?.NavPerShare, nav != null && Trusted(nav.NavStatus),
                eps, eps != null && Trusted(epsStatus),
                lev?.DebtToEquity, lev != null && Trusted(lev.LeverageStatus));
        }
        return result;
    }

    /// <summary>Dividend records per base symbol (e.g. "JKH"), by 12-month period ending at the session.</summary>
    private async Task<(Dictionary<string, DividendRecord> Records, DateTime? Earliest, string? Note)> LoadDividendRecordsAsync(
        DateOnly session, CancellationToken ct)
    {
        var end = session.ToDateTime(TimeOnly.MaxValue);
        var periods = _o.MinDividendYears + 1;
        var from = end.AddYears(-periods);
        var rows = await _db.Dividends.AsNoTracking()
            .Where(d => d.RecordDate > from && d.RecordDate <= end)
            .Select(d => new { d.BaseSymbol, d.RecordDate, d.VotingDivPerShare })
            .ToListAsync(ct);
        var earliest = await _db.Dividends.AsNoTracking().MinAsync(d => (DateTime?)d.RecordDate, ct);

        var covered = 0;
        for (var k = 0; k < periods; k++)
        {
            if (earliest == null || end.AddYears(-(k + 1)) < earliest.Value.AddDays(-31)) break;
            covered++;
        }

        var result = new Dictionary<string, DividendRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in rows.GroupBy(r => r.BaseSymbol, StringComparer.OrdinalIgnoreCase))
        {
            var byYear = new List<decimal>();
            for (var k = 0; k < periods; k++)
            {
                var hi = end.AddYears(-k);
                var lo = end.AddYears(-(k + 1));
                byYear.Add(g.Where(r => r.RecordDate > lo && r.RecordDate <= hi).Sum(r => r.VotingDivPerShare));
            }
            result[g.Key] = new DividendRecord(byYear, covered);
        }

        var note = covered < _o.MinDividendYears
            ? $"Dividend history covers {covered} of the {_o.MinDividendYears} years long-term holds need (starts {earliest:d MMM yyyy})."
            : null;
        return (result, earliest, note);
    }

    // ── Grading ──────────────────────────────────────────────────────────────

    private async Task<int> GradeOpenAsync(MarketContext market, CancellationToken ct)
    {
        var open = await _db.StockRecommendations
            .Where(r => r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered)
            .ToListAsync(ct);
        if (open.Count == 0) return 0;

        var symbols = open.Select(r => r.Symbol).Distinct().ToList();
        var minDate = open.Min(r => r.SessionDate);
        var bars = (await _db.CsePriceDaily.AsNoTracking()
                .Where(p => symbols.Contains(p.Symbol) && p.TradeDate > minDate)
                .Select(p => new { p.Symbol, p.TradeDate, p.Open, p.High, p.Low, p.Close, p.ShareVolume, p.Turnover })
                .ToListAsync(ct))
            .GroupBy(p => p.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key,
                g => g.OrderBy(p => p.TradeDate)
                    .Select(p => new DayBar(p.TradeDate, p.Open, p.High, p.Low, p.Close, p.ShareVolume, p.Turnover))
                    .ToList(),
                StringComparer.OrdinalIgnoreCase);

        var bases = symbols.Select(CseSymbols.BaseOf).Distinct().ToList();
        var divs = (await _db.Dividends.AsNoTracking()
                .Where(d => bases.Contains(d.BaseSymbol))
                .Select(d => new { d.BaseSymbol, d.RecordDate, d.VotingDivPerShare })
                .ToListAsync(ct))
            .GroupBy(d => d.BaseSymbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(d => (Date: DateOnly.FromDateTime(d.RecordDate), Dps: d.VotingDivPerShare)).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var graded = 0;
        foreach (var r in open)
        {
            bars.TryGetValue(r.Symbol, out var b);
            b ??= new List<DayBar>();
            divs.TryGetValue(CseSymbols.BaseOf(r.Symbol), out var d);
            d ??= new();

            decimal Dividends(DateOnly from, DateOnly to) => d.Where(x => x.Date > from && x.Date <= to).Sum(x => x.Dps);

            if (r.Kind == RecommendationKind.HoldingReview)
            {
                RecommendationGrader.GradeReview(r, b, market, _o);
            }
            else
            {
                DateOnly? broken = null;
                if (r.Kind == RecommendationKind.LongTermHold && r.DividendPerShareAtCreate is > 0)
                {
                    // A cut: over a 13-month window (some leeway for a late payment), less than 90% of what was paid before the pick.
                    foreach (var day in market.Calendar.Where(c => c >= r.SessionDate.AddYears(1)))
                    {
                        if (Dividends(day.AddDays(-395), day) < r.DividendPerShareAtCreate.Value * 0.9m) { broken = day; break; }
                    }
                }
                RecommendationGrader.GradePick(r, b, market, Dividends, broken, _o);
            }

            if (r.Status is not (RecommendationStatus.Waiting or RecommendationStatus.Entered)) graded++;
            r.UpdatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return graded;
    }

    // ── Alerts while the market is open ──────────────────────────────────────

    private sealed record PickAlert(StockRecommendation Pick, HoldingAlertKind Kind, string Title, string Body);

    /// <summary>
    /// Notifies users with holding alerts switched on when a saved pick's price reaches its buy price,
    /// its target or its stop. Each pick notifies once per kind. Returns the alerts sent.
    /// </summary>
    public async Task<int> SendPickAlertsAsync(CancellationToken ct)
    {
        if (!_o.Alerts) return 0;

        var users = await _db.HoldingAlertSettings.AsNoTracking().Where(s => s.Enabled).Select(s => s.UserId).ToListAsync(ct);
        if (users.Count == 0) return 0;

        var picks = await _db.StockRecommendations.AsNoTracking()
            .Where(r => r.Kind != RecommendationKind.HoldingReview
                        && (r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered))
            .ToListAsync(ct);
        if (picks.Count == 0) return 0;

        var symbols = picks.Select(p => p.Symbol).Distinct().ToList();
        var prices = await _db.Stocks.AsNoTracking()
            .Where(s => symbols.Contains(s.Symbol) && s.Price > 0)
            .ToDictionaryAsync(s => s.Symbol, s => s.Price, StringComparer.OrdinalIgnoreCase, ct);

        var alerts = new List<PickAlert>();
        foreach (var p in picks)
        {
            if (!prices.TryGetValue(p.Symbol, out var price)) continue;
            var name = CseSymbols.BaseOf(p.Symbol);
            var kind = p.Kind == RecommendationKind.Trade ? "trade" : "long-term hold";
            var plan = $"Buy {p.BuyPrice:0.00}, target {(p.TargetPrice is { } t ? t.ToString("0.00", CultureInfo.InvariantCulture) : "none")}, stop {p.StopLoss:0.00}. Saved pick, not an order.";

            if (p.Status == RecommendationStatus.Waiting && price <= p.BuyPrice)
                alerts.Add(new PickAlert(p, HoldingAlertKind.PickBuyZone, $"{name} reached its buy price ({kind})", $"Now {price:0.00}. {plan}"));
            else if (p.Status == RecommendationStatus.Entered && p.TargetPrice is { } target && price >= target)
                alerts.Add(new PickAlert(p, HoldingAlertKind.PickTarget, $"{name} reached its target ({kind})", $"Now {price:0.00}. {plan}"));
            else if (p.Status == RecommendationStatus.Entered && price <= p.StopLoss)
                alerts.Add(new PickAlert(p, HoldingAlertKind.PickStop, $"{name} is below its stop-loss ({kind})",
                    $"Now {price:0.00}. {plan}" + (p.Kind == RecommendationKind.LongTermHold ? " A hold's stop counts on the weekly close." : "")));
        }
        if (alerts.Count == 0) return 0;

        var profiles = await _db.Profiles.AsNoTracking().Where(pr => users.Contains(pr.UserId)).ToDictionaryAsync(pr => pr.UserId, ct);
        var sent = 0;
        foreach (var userId in users)
        {
            profiles.TryGetValue(userId, out var profile);
            long chatId = 0;
            var hasTelegram = profile != null && long.TryParse(profile.TelegramId, out chatId) && chatId != 0;

            foreach (var a in alerts)
            {
                var key = $"pick:{a.Pick.Id}";
                var evt = new HoldingAlertEvent
                {
                    UserId = userId,
                    Symbol = a.Pick.Symbol,
                    Kind = a.Kind,
                    DedupeKey = key,
                    Title = a.Title.Length > 200 ? a.Title[..200] : a.Title,
                    Body = a.Body.Length > 1000 ? a.Body[..1000] : a.Body,
                    SentAt = DateTime.UtcNow,
                };
                _db.HoldingAlertEvents.Add(evt);
                try
                {
                    // The unique (UserId, Symbol, Kind, DedupeKey) index stops a second send.
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    _db.Entry(evt).State = EntityState.Detached;
                    continue;
                }

                try
                {
                    if (hasTelegram) await _telegram.SendMessageAsync(chatId, $"{a.Title}\n{a.Body}");
                    await _push.SendToUserAsync(userId, a.Title, a.Body, new Dictionary<string, object?>
                    {
                        ["type"] = "pick-alert",
                        ["kind"] = a.Kind.ToString(),
                        ["symbol"] = a.Pick.Symbol,
                        ["recommendationId"] = a.Pick.Id,
                    }, ct);
                    sent++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Pick alert {Kind} for {Symbol} recorded but not delivered.", a.Kind, a.Pick.Symbol);
                }
            }
        }
        return sent;
    }

    // ── Reading ──────────────────────────────────────────────────────────────

    public sealed record PickDto(
        long Id, string Symbol, string Kind, string Status, string? Verdict, DateOnly SessionDate,
        decimal PriceAtCreate, decimal? BuyPrice, decimal? TargetPrice, decimal? StopLoss,
        decimal? NetGainAtTargetPercent, decimal? NetLossAtStopPercent, DateOnly? BuyBy, DateOnly? HoldUntil,
        int Score, string Confidence, List<Reason> Reasons, string? Sector, string RuleVersion,
        DateOnly? EnteredOn, decimal? EntryPrice, DateOnly? ClosedOn, decimal? ExitPrice, string? CloseReason,
        decimal? DividendsReceived, decimal? NetReturnPercent, decimal? AspiReturnPercent, bool? BeatAspi,
        decimal? LastPrice, decimal? UnrealisedPercent);

    private static readonly RecommendationStatus[] OpenStatuses = [RecommendationStatus.Waiting, RecommendationStatus.Entered];

    public async Task<List<PickDto>> ListPicksAsync(string? kind, string? status, int take, CancellationToken ct)
    {
        var q = _db.StockRecommendations.AsNoTracking().Where(r => r.Kind != RecommendationKind.HoldingReview);
        if (string.Equals(kind, "trade", StringComparison.OrdinalIgnoreCase)) q = q.Where(r => r.Kind == RecommendationKind.Trade);
        else if (string.Equals(kind, "hold", StringComparison.OrdinalIgnoreCase)) q = q.Where(r => r.Kind == RecommendationKind.LongTermHold);

        if (string.Equals(status, "closed", StringComparison.OrdinalIgnoreCase))
            q = q.Where(r => r.Status != RecommendationStatus.Waiting && r.Status != RecommendationStatus.Entered);
        else if (!string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
            q = q.Where(r => r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered);

        var rows = await q.OrderByDescending(r => r.SessionDate).ThenByDescending(r => r.Score)
            .Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
        return await ToDtosAsync(rows, ct);
    }

    /// <summary>The user's holding reviews from the latest session that has any.</summary>
    public async Task<List<PickDto>> ListHoldingReviewsAsync(string userId, CancellationToken ct)
    {
        var latest = await _db.StockRecommendations.AsNoTracking()
            .Where(r => r.Kind == RecommendationKind.HoldingReview && r.UserId == userId)
            .MaxAsync(r => (DateOnly?)r.SessionDate, ct);
        if (latest == null) return new();
        var rows = await _db.StockRecommendations.AsNoTracking()
            .Where(r => r.Kind == RecommendationKind.HoldingReview && r.UserId == userId && r.SessionDate == latest)
            .OrderBy(r => r.Verdict).ThenBy(r => r.Symbol)
            .ToListAsync(ct);
        return await ToDtosAsync(rows, ct);
    }

    private async Task<List<PickDto>> ToDtosAsync(List<StockRecommendation> rows, CancellationToken ct)
    {
        var symbols = rows.Select(r => r.Symbol).Distinct().ToList();
        var prices = await _db.Stocks.AsNoTracking()
            .Where(s => symbols.Contains(s.Symbol) && s.Price > 0)
            .ToDictionaryAsync(s => s.Symbol, s => s.Price, StringComparer.OrdinalIgnoreCase, ct);

        return rows.Select(r =>
        {
            decimal? last = prices.TryGetValue(r.Symbol, out var p) ? p : null;
            List<Reason> reasons;
            try { reasons = JsonSerializer.Deserialize<List<Reason>>(r.ReasonsJson, Json) ?? new(); }
            catch (JsonException) { reasons = new(); }
            return new PickDto(
                r.Id, r.Symbol, r.Kind.ToString(), r.Status.ToString(), r.Verdict?.ToString(), r.SessionDate,
                r.PriceAtCreate, r.BuyPrice, r.TargetPrice, r.StopLoss,
                r.NetGainAtTargetPercent, r.NetLossAtStopPercent, r.BuyBy, r.HoldUntil,
                r.Score, r.Confidence, reasons, r.Sector, r.RuleVersion,
                r.EnteredOn, r.EntryPrice, r.ClosedOn, r.ExitPrice, r.CloseReason,
                r.DividendsReceived, r.NetReturnPercent, r.AspiReturnPercent, r.BeatAspi,
                last, RecommendationGrader.UnrealisedPercent(r, last));
        }).ToList();
    }

    public sealed record ScoreLine(string Group, int Closed, int BeatAspi, int Profitable, decimal? AvgNetReturnPercent, decimal? AvgAspiReturnPercent);

    public sealed record Scoreboard(
        int OpenPicks, int WaitingPicks, int EnteredPicks, int Missed,
        List<ScoreLine> ByKind, List<ScoreLine> ByConfidence, List<ScoreLine> BySignal, List<ScoreLine> ByVerdict,
        List<string> RuleVersions);

    /// <summary>How closed picks did, after fees and against the ASPI, by kind, confidence, signal and review verdict.</summary>
    public async Task<Scoreboard> GetScoreboardAsync(string? ruleVersion, string? userId, CancellationToken ct)
    {
        var q = _db.StockRecommendations.AsNoTracking()
            .Where(r => r.Kind != RecommendationKind.HoldingReview || r.UserId == userId);
        if (!string.IsNullOrWhiteSpace(ruleVersion)) q = q.Where(r => r.RuleVersion == ruleVersion);
        var rows = await q.Select(r => new
        {
            r.Kind, r.Status, r.Confidence, r.ReasonsJson, r.Verdict, r.NetReturnPercent, r.AspiReturnPercent, r.BeatAspi, r.RuleVersion,
        }).ToListAsync(ct);

        var versions = rows.Select(r => r.RuleVersion).Distinct().OrderBy(v => v).ToList();
        var picks = rows.Where(r => r.Kind != RecommendationKind.HoldingReview).ToList();
        var closed = picks.Where(r => r.Status is RecommendationStatus.HitTarget or RecommendationStatus.HitStop or RecommendationStatus.Expired
                                      && r.NetReturnPercent != null).ToList();
        var reviews = rows.Where(r => r.Kind == RecommendationKind.HoldingReview && r.Status == RecommendationStatus.Reviewed).ToList();

        ScoreLine Line(string group, IEnumerable<(decimal? Net, decimal? Aspi, bool? Beat)> items)
        {
            var list = items.ToList();
            return new ScoreLine(group, list.Count,
                list.Count(i => i.Beat == true),
                list.Count(i => i.Net > 0),
                list.Count == 0 ? null : Math.Round(list.Average(i => i.Net ?? 0m), 2),
                list.Count == 0 ? null : Math.Round(list.Average(i => i.Aspi ?? 0m), 2));
        }

        var byKind = closed.GroupBy(r => r.Kind)
            .Select(g => Line(g.Key == RecommendationKind.Trade ? "Trades" : "Long-term holds",
                g.Select(r => (r.NetReturnPercent, r.AspiReturnPercent, r.BeatAspi)))).ToList();
        var byConfidence = closed.GroupBy(r => r.Confidence)
            .Select(g => Line(g.Key, g.Select(r => (r.NetReturnPercent, r.AspiReturnPercent, r.BeatAspi)))).ToList();

        var signals = new Dictionary<string, List<(decimal?, decimal?, bool?)>>();
        foreach (var r in closed)
        {
            List<Reason>? reasons;
            try { reasons = JsonSerializer.Deserialize<List<Reason>>(r.ReasonsJson, Json); }
            catch (JsonException) { reasons = null; }
            foreach (var code in (reasons ?? new()).Select(x => x.Code).Distinct())
            {
                if (code is "target" or "position-size" or "buy-near-support") continue;
                if (!signals.TryGetValue(code, out var l)) signals[code] = l = new();
                l.Add((r.NetReturnPercent, r.AspiReturnPercent, r.BeatAspi));
            }
        }
        var bySignal = signals.Select(kv => Line(kv.Key, kv.Value)).OrderByDescending(l => l.Closed).ToList();
        var byVerdict = reviews.GroupBy(r => r.Verdict?.ToString() ?? "?")
            .Select(g => Line(g.Key, g.Select(r => (r.NetReturnPercent, r.AspiReturnPercent, r.BeatAspi)))).ToList();

        return new Scoreboard(
            picks.Count(r => OpenStatuses.Contains(r.Status)),
            picks.Count(r => r.Status == RecommendationStatus.Waiting),
            picks.Count(r => r.Status == RecommendationStatus.Entered),
            picks.Count(r => r.Status == RecommendationStatus.Missed),
            byKind, byConfidence, bySignal, byVerdict, versions);
    }

    /// <summary>Sets sectors from a symbol → sector map (null or empty clears). Returns rows changed.</summary>
    public async Task<int> SetSectorsAsync(Dictionary<string, string?> sectors, CancellationToken ct)
    {
        var map = sectors.ToDictionary(kv => CseSymbols.ToLookup(kv.Key), kv => string.IsNullOrWhiteSpace(kv.Value) ? null : kv.Value.Trim(),
            StringComparer.OrdinalIgnoreCase);
        var keys = map.Keys.ToList();
        var rows = await _db.CseSecurities.Where(s => keys.Contains(s.Symbol)).ToListAsync(ct);
        foreach (var s in rows)
        {
            var v = map[s.Symbol];
            s.Sector = v is { Length: > 100 } ? v[..100] : v;
            s.UpdatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return rows.Count;
    }

    public async Task<List<RecommendationRun>> RecentRunsAsync(int take, CancellationToken ct) =>
        await _db.RecommendationRuns.AsNoTracking().OrderByDescending(r => r.SessionDate).Take(take).ToListAsync(ct);
}
