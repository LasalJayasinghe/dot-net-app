using System.Globalization;
using System.Text.Json;
using dotnetApp.Application.Interface;
using dotnetApp.Application.Trading.Engine;
using dotnetApp.Application.Trading.Market;
using dotnetApp.Domain.Entities;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace dotnetApp.Application.Services.Recommendations.Crypto;

/// <summary>
/// Crypto recommendations for every liquid coin on Binance spot (USDT pairs): once a day, after the daily
/// candle closes at 00:00 UTC, it grades the saved picks and makes new ones from Binance's public daily
/// candles. Nothing is ever traded; picks are saved so their record can be judged against Bitcoin after
/// fees. Every few minutes it alerts on saved picks from live prices. See Docs/crypto-recommendations.md.
/// </summary>
public class CryptoRecommendationService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly RecommendationStatus[] OpenStatuses = [RecommendationStatus.Waiting, RecommendationStatus.Entered];

    private readonly AppDbContext _db;
    private readonly TelegramService _telegram;
    private readonly IPushNotificationService _push;
    private readonly BinanceMarketClient _binance;
    private readonly CryptoRecommendationOptions _o;
    private readonly ILogger<CryptoRecommendationService> _logger;

    public CryptoRecommendationService(
        AppDbContext db,
        TelegramService telegram,
        IPushNotificationService push,
        IHttpClientFactory http,
        IOptions<CryptoRecommendationOptions> options,
        ILogger<CryptoRecommendationService> logger)
    {
        _db = db;
        _telegram = telegram;
        _push = push;
        _binance = new BinanceMarketClient(http, logger);
        _o = options.Value;
        _logger = logger;
    }

    public CryptoRecommendationOptions Options => _o;

    private string BtcSymbol => "BTC" + _o.QuoteAsset;

    /// <summary>The newest UTC day whose daily candle has closed.</summary>
    public static DateOnly LastClosedDay(DateTime utcNow) => DateOnly.FromDateTime(utcNow).AddDays(-1);

    public sealed record RunResult(DateOnly CandleDate, bool Ran, int CoinsScanned, int CoinsLiquid, int PicksCreated, int Graded, string Note);

    /// <summary>True once the day's run is due and hasn't happened yet.</summary>
    public async Task<bool> IsRunDueAsync(DateTime utcNow, CancellationToken ct)
    {
        if (utcNow.TimeOfDay < TimeSpan.FromMinutes(_o.RunAfterUtcMinutes)) return false;
        var day = LastClosedDay(utcNow);
        return !await _db.CryptoRecommendationRuns.AnyAsync(r => r.CandleDate == day, ct);
    }

    // ── Daily run ────────────────────────────────────────────────────────────

    /// <summary>
    /// Grades and makes picks for the newest closed daily candle, once a day (or again with
    /// <paramref name="force"/>, which only adds picks for coins that don't have one yet).
    /// </summary>
    public async Task<RunResult> RunLatestAsync(bool force, CancellationToken ct)
    {
        var day = LastClosedDay(DateTime.UtcNow);
        var existing = await _db.CryptoRecommendationRuns.FirstOrDefaultAsync(r => r.CandleDate == day, ct);
        if (existing != null && !force) return new RunResult(day, false, 0, 0, 0, 0, "Already ran for this day.");

        var btc = await LoadBarsAsync(BtcSymbol, _o.HistoryDays, ct);
        if (btc.Count == 0 || btc[^1].Date != day)
            return new RunResult(day, false, 0, 0, 0, 0, "Bitcoin's daily candle for the day isn't available from Binance yet.");

        var notes = new List<string>();
        List<BinanceMarketClient.SpotPair> universe;
        try
        {
            universe = await _binance.GetSpotUniverseAsync(_o.QuoteAsset, _o.ExcludeBases, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Couldn't load the Binance spot pair list.");
            return new RunResult(day, false, 0, 0, 0, 0, "Couldn't load the Binance pair list.");
        }

        // A coin that trades well under the floor today won't have a median above it: skip the download.
        var scan = universe
            .Where(p => p.QuoteVolume24h >= _o.MinMedianQuoteVolume * 0.3m)
            .Take(_o.MaxCoinsScanned)
            .ToList();
        if (universe.Count(p => p.QuoteVolume24h >= _o.MinMedianQuoteVolume * 0.3m) > scan.Count)
            notes.Add($"Only the busiest {scan.Count} pairs were scanned (MaxCoinsScanned).");

        var openPicks = await _db.CryptoRecommendations
            .Where(r => r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered)
            .ToListAsync(ct);
        var symbols = scan.Select(p => p.Symbol)
            .Concat(openPicks.Select(p => p.Symbol))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(s => !string.Equals(s, BtcSymbol, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var bars = await LoadManyAsync(symbols, ct);
        bars[BtcSymbol] = btc;
        var failed = symbols.Count(s => !bars.ContainsKey(s));
        if (failed > 0) notes.Add($"{failed} pair(s) couldn't be downloaded.");

        var graded = await GradeAsync(openPicks, bars, btc, day, ct);
        var (liquid, created) = await GenerateAsync(scan, bars, btc, day, notes, ct);

        if (existing == null)
        {
            existing = new CryptoRecommendationRun { CandleDate = day };
            _db.CryptoRecommendationRuns.Add(existing);
        }
        existing.CoinsScanned = scan.Count;
        existing.CoinsLiquid = liquid;
        existing.PicksCreated += created;
        existing.Graded += graded;
        existing.RuleVersion = _o.RuleVersion;
        existing.Notes = string.Join(" ", notes);
        existing.RanAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Crypto recommendations for {Day}: {Scanned} scanned, {Liquid} liquid, {Picks} picks, {Graded} graded.",
            day, scan.Count, liquid, created, graded);
        return new RunResult(day, true, scan.Count, liquid, created, graded, existing.Notes);
    }

    private async Task<List<CryptoBar>> LoadBarsAsync(string symbol, int days, CancellationToken ct)
    {
        var candles = await _binance.GetClosedCandlesAsync(new CandleFeed(symbol, "1d"), days, null, null, ct);
        return candles
            .Select(c => new CryptoBar(DateOnly.FromDateTime(c.OpenTime), c.Open, c.High, c.Low, c.Close, c.QuoteVolume))
            .OrderBy(b => b.Date)
            .ToList();
    }

    /// <summary>Daily candles for many pairs, a few requests at a time. Pairs that fail are left out.</summary>
    private async Task<Dictionary<string, List<CryptoBar>>> LoadManyAsync(List<string> symbols, CancellationToken ct)
    {
        var result = new Dictionary<string, List<CryptoBar>>(StringComparer.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(4);
        var tasks = symbols.Select(async s =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var b = await LoadBarsAsync(s, _o.HistoryDays, ct);
                lock (result) result[s] = b;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Daily candles for {Symbol} failed.", s);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        return result;
    }

    // ── Making picks ─────────────────────────────────────────────────────────

    private async Task<(int Liquid, int Created)> GenerateAsync(
        List<BinanceMarketClient.SpotPair> scan, Dictionary<string, List<CryptoBar>> bars, List<CryptoBar> btc,
        DateOnly day, List<string> notes, CancellationToken ct)
    {
        var analyses = new List<(CryptoAnalysis A, BinanceMarketClient.SpotPair Pair)>();
        var young = 0;
        foreach (var pair in scan)
        {
            if (!bars.TryGetValue(pair.Symbol, out var b) || b.Count == 0 || b[^1].Date != day) continue;
            var a = CryptoRecommendationRules.Analyze(pair.Symbol, b, btc, _o);
            if (a == null) { young++; continue; }
            analyses.Add((a, pair));
        }
        var liquid = analyses.Count(x => x.A.Liquid);
        if (young > 0) notes.Add($"{young} coin(s) have fewer than {Math.Max(CryptoRecommendationRules.MinBars, _o.MinHistoryDays)} days of history.");

        var weak = CryptoRecommendationRules.WeakMarket(btc);
        if (weak) notes.Add("Bitcoin is below its 50-day average: fewer picks, lower buy prices.");
        var limit = weak ? Math.Max(1, (_o.MaxPicksPerDay + 1) / 2) : _o.MaxPicksPerDay;

        var open = await _db.CryptoRecommendations.AsNoTracking()
            .Where(r => r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered)
            .Select(r => r.Symbol)
            .ToListAsync(ct);
        var todays = await _db.CryptoRecommendations.AsNoTracking()
            .Where(r => r.CandleDate == day)
            .Select(r => r.Symbol)
            .ToListAsync(ct);
        var taken = open.Concat(todays).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var slots = Math.Min(limit - todays.Count, _o.MaxOpenPicks - open.Count);

        var created = 0;
        var whyNot = new Dictionary<string, int>();
        foreach (var (a, pair) in analyses.Where(x => x.A.Liquid).OrderByDescending(x => x.A.Score))
        {
            if (created >= slots) break;
            if (taken.Contains(a.Symbol)) continue;

            var plan = CryptoRecommendationRules.BuildTrade(a, weak, pair.TickSize, _o, out var why);
            if (plan == null)
            {
                var key = why?.Split(' ')[0] switch
                {
                    "score" => "score too low",
                    "net" => "gain after fees too small",
                    _ => why ?? "?",
                };
                whyNot[key] = whyNot.TryGetValue(key, out var n) ? n + 1 : 1;
                continue;
            }

            _db.CryptoRecommendations.Add(NewPick(a, pair, plan, day, CryptoRecommendationRules.CloseOn(btc, day)));
            taken.Add(a.Symbol);
            created++;
        }
        if (slots <= 0) notes.Add("No room for new picks today (daily or open-pick limit reached).");
        else if (whyNot.Count > 0)
            notes.Add("Liquid coins left out: " + string.Join(", ", whyNot.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} ({kv.Value})")) + ".");

        await _db.SaveChangesAsync(ct);
        return (liquid, created);
    }

    private CryptoRecommendation NewPick(CryptoAnalysis a, BinanceMarketClient.SpotPair pair, CryptoPickPlan plan, DateOnly day, decimal? btcClose)
    {
        var reasons = new List<Reason>(plan.Reasons);
        reasons.AddRange(a.Reasons.Where(r => r.Code is not ("illiquid" or "recent-pump")));
        var size = a.MaxPositionUsd(_o);
        reasons.Add(new Reason("position-size",
            $"Keep the position under ${size.ToString("#,0", CultureInfo.InvariantCulture)} ({_o.MaxPositionPercentOfVolume:0.#}% of median daily trading)",
            size));

        return new CryptoRecommendation
        {
            CandleDate = day,
            Symbol = a.Symbol,
            BaseAsset = pair.BaseAsset,
            PriceAtCreate = a.Close,
            BuyPrice = plan.BuyPrice,
            TargetPrice = plan.TargetPrice,
            StopLoss = plan.StopLoss,
            NetGainAtTargetPercent = plan.NetGainAtTarget,
            NetLossAtStopPercent = plan.NetLossAtStop,
            BuyBy = day.AddDays(_o.BuyWithinDays),
            MedianQuoteVolume = a.MedianQuoteVolume,
            Score = a.Score,
            Confidence = CryptoRecommendationRules.Confidence(a.Score),
            ReasonsJson = JsonSerializer.Serialize(reasons, Json),
            RuleVersion = _o.RuleVersion,
            BtcAtCreate = btcClose,
            Status = RecommendationStatus.Waiting,
        };
    }

    // ── Grading ──────────────────────────────────────────────────────────────

    private async Task<int> GradeAsync(
        List<CryptoRecommendation> open, Dictionary<string, List<CryptoBar>> bars, List<CryptoBar> btc, DateOnly day, CancellationToken ct)
    {
        var graded = 0;
        foreach (var r in open)
        {
            bars.TryGetValue(r.Symbol, out var b);
            CryptoRecommendationGrader.GradePick(r, b ?? new List<CryptoBar>(), btc, day, _o);
            if (r.Status is not (RecommendationStatus.Waiting or RecommendationStatus.Entered)) graded++;
            r.UpdatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return graded;
    }

    // ── Alerts from live prices ──────────────────────────────────────────────

    private sealed record PickAlert(CryptoRecommendation Pick, HoldingAlertKind Kind, string Title, string Body);

    /// <summary>
    /// Notifies users with holding alerts switched on when a saved pick's live price reaches its buy price,
    /// its target or its stop. Each pick notifies once per kind. Returns the alerts sent.
    /// </summary>
    public async Task<int> SendPickAlertsAsync(CancellationToken ct)
    {
        if (!_o.Alerts) return 0;

        var users = await _db.HoldingAlertSettings.AsNoTracking().Where(s => s.Enabled).Select(s => s.UserId).ToListAsync(ct);
        if (users.Count == 0) return 0;

        var picks = await _db.CryptoRecommendations.AsNoTracking()
            .Where(r => r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered)
            .ToListAsync(ct);
        if (picks.Count == 0) return 0;

        Dictionary<string, decimal> prices;
        try { prices = await _binance.GetLastPricesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Live prices for crypto pick alerts failed.");
            return 0;
        }

        var alerts = new List<PickAlert>();
        foreach (var p in picks)
        {
            if (!prices.TryGetValue(p.Symbol, out var price)) continue;
            var plan = $"Buy {CryptoRecommendationRules.Price(p.BuyPrice)}, target {CryptoRecommendationRules.Price(p.TargetPrice)}, " +
                       $"stop {CryptoRecommendationRules.Price(p.StopLoss)}. Saved pick, not an order.";
            var now = CryptoRecommendationRules.Price(price);

            if (p.Status == RecommendationStatus.Waiting && price <= p.BuyPrice)
                alerts.Add(new PickAlert(p, HoldingAlertKind.PickBuyZone, $"{p.BaseAsset} reached its buy price (crypto pick)", $"Now {now}. {plan}"));
            else if (p.Status == RecommendationStatus.Entered && price >= p.TargetPrice)
                alerts.Add(new PickAlert(p, HoldingAlertKind.PickTarget, $"{p.BaseAsset} reached its target (crypto pick)", $"Now {now}. {plan}"));
            else if (p.Status == RecommendationStatus.Entered && price <= p.StopLoss)
                alerts.Add(new PickAlert(p, HoldingAlertKind.PickStop, $"{p.BaseAsset} is below its stop-loss (crypto pick)", $"Now {now}. {plan}"));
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
                var evt = new HoldingAlertEvent
                {
                    UserId = userId,
                    Symbol = a.Pick.Symbol,
                    Kind = a.Kind,
                    DedupeKey = $"crypto-pick:{a.Pick.Id}",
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
                        ["type"] = "crypto-pick-alert",
                        ["kind"] = a.Kind.ToString(),
                        ["symbol"] = a.Pick.Symbol,
                        ["recommendationId"] = a.Pick.Id,
                    }, ct);
                    sent++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Crypto pick alert {Kind} for {Symbol} recorded but not delivered.", a.Kind, a.Pick.Symbol);
                }
            }
        }
        return sent;
    }

    // ── Reading ──────────────────────────────────────────────────────────────

    public sealed record CryptoPickDto(
        long Id, string Symbol, string BaseAsset, string Status, DateOnly CandleDate,
        decimal PriceAtCreate, decimal BuyPrice, decimal TargetPrice, decimal StopLoss,
        decimal NetGainAtTargetPercent, decimal NetLossAtStopPercent, DateOnly BuyBy, DateOnly? HoldUntil,
        decimal MedianQuoteVolume, int Score, string Confidence, List<Reason> Reasons, string RuleVersion,
        DateOnly? EnteredOn, decimal? EntryPrice, DateOnly? ClosedOn, decimal? ExitPrice, string? CloseReason,
        decimal? NetReturnPercent, decimal? BtcReturnPercent, bool? BeatBtc,
        decimal? LastPrice, decimal? UnrealisedPercent);

    /// <summary>Saved picks. <paramref name="status"/>: open | closed | all. Open picks carry the live price.</summary>
    public async Task<List<CryptoPickDto>> ListPicksAsync(string? status, int take, CancellationToken ct)
    {
        var q = _db.CryptoRecommendations.AsNoTracking();
        if (string.Equals(status, "closed", StringComparison.OrdinalIgnoreCase))
            q = q.Where(r => r.Status != RecommendationStatus.Waiting && r.Status != RecommendationStatus.Entered);
        else if (!string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
            q = q.Where(r => r.Status == RecommendationStatus.Waiting || r.Status == RecommendationStatus.Entered);

        var rows = await q.OrderByDescending(r => r.CandleDate).ThenByDescending(r => r.Score)
            .Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);

        Dictionary<string, decimal> prices = new(StringComparer.OrdinalIgnoreCase);
        if (rows.Any(r => OpenStatuses.Contains(r.Status)))
        {
            try { prices = await _binance.GetLastPricesAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Live prices for crypto picks failed.");
            }
        }

        return rows.Select(r =>
        {
            decimal? last = prices.TryGetValue(r.Symbol, out var p) ? p : null;
            List<Reason> reasons;
            try { reasons = JsonSerializer.Deserialize<List<Reason>>(r.ReasonsJson, Json) ?? new(); }
            catch (JsonException) { reasons = new(); }
            return new CryptoPickDto(
                r.Id, r.Symbol, r.BaseAsset, r.Status.ToString(), r.CandleDate,
                r.PriceAtCreate, r.BuyPrice, r.TargetPrice, r.StopLoss,
                r.NetGainAtTargetPercent, r.NetLossAtStopPercent, r.BuyBy, r.HoldUntil,
                r.MedianQuoteVolume, r.Score, r.Confidence, reasons, r.RuleVersion,
                r.EnteredOn, r.EntryPrice, r.ClosedOn, r.ExitPrice, r.CloseReason,
                r.NetReturnPercent, r.BtcReturnPercent, r.BeatBtc,
                last, CryptoRecommendationGrader.UnrealisedPercent(r, last, _o));
        }).ToList();
    }

    public sealed record ScoreLine(string Group, int Closed, int BeatBtc, int Profitable, decimal? AvgNetReturnPercent, decimal? AvgBtcReturnPercent);

    public sealed record Scoreboard(
        int OpenPicks, int WaitingPicks, int EnteredPicks, int Missed,
        List<ScoreLine> Overall, List<ScoreLine> ByResult, List<ScoreLine> ByConfidence, List<ScoreLine> BySignal,
        List<string> RuleVersions);

    /// <summary>How closed picks did after fees and against Bitcoin: overall, by result, by confidence and by signal.</summary>
    public async Task<Scoreboard> GetScoreboardAsync(string? ruleVersion, CancellationToken ct)
    {
        var q = _db.CryptoRecommendations.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(ruleVersion)) q = q.Where(r => r.RuleVersion == ruleVersion);
        var rows = await q.Select(r => new
        {
            r.Status, r.Confidence, r.ReasonsJson, r.NetReturnPercent, r.BtcReturnPercent, r.BeatBtc, r.RuleVersion,
        }).ToListAsync(ct);

        var versions = rows.Select(r => r.RuleVersion).Distinct().OrderBy(v => v).ToList();
        var closed = rows.Where(r => r.Status is RecommendationStatus.HitTarget or RecommendationStatus.HitStop or RecommendationStatus.Expired
                                     && r.NetReturnPercent != null).ToList();

        ScoreLine Line(string group, IEnumerable<(decimal? Net, decimal? Btc, bool? Beat)> items)
        {
            var list = items.ToList();
            var withBtc = list.Where(i => i.Btc != null).ToList();
            return new ScoreLine(group, list.Count,
                list.Count(i => i.Beat == true),
                list.Count(i => i.Net > 0),
                list.Count == 0 ? null : Math.Round(list.Average(i => i.Net ?? 0m), 2),
                withBtc.Count == 0 ? null : Math.Round(withBtc.Average(i => i.Btc!.Value), 2));
        }

        var overall = new List<ScoreLine>();
        if (closed.Count > 0)
            overall.Add(Line("All closed picks", closed.Select(r => (r.NetReturnPercent, r.BtcReturnPercent, r.BeatBtc))));
        var byResult = closed.GroupBy(r => r.Status)
            .Select(g => Line(g.Key switch
            {
                RecommendationStatus.HitTarget => "Target reached",
                RecommendationStatus.HitStop => "Stopped out",
                _ => "Closed at time limit",
            }, g.Select(r => (r.NetReturnPercent, r.BtcReturnPercent, r.BeatBtc)))).ToList();
        var byConfidence = closed.GroupBy(r => r.Confidence)
            .Select(g => Line(g.Key, g.Select(r => (r.NetReturnPercent, r.BtcReturnPercent, r.BeatBtc)))).ToList();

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
                l.Add((r.NetReturnPercent, r.BtcReturnPercent, r.BeatBtc));
            }
        }
        var bySignal = signals.Select(kv => Line(kv.Key, kv.Value)).OrderByDescending(l => l.Closed).ToList();

        return new Scoreboard(
            rows.Count(r => OpenStatuses.Contains(r.Status)),
            rows.Count(r => r.Status == RecommendationStatus.Waiting),
            rows.Count(r => r.Status == RecommendationStatus.Entered),
            rows.Count(r => r.Status == RecommendationStatus.Missed),
            overall, byResult, byConfidence, bySignal, versions);
    }

    public async Task<List<CryptoRecommendationRun>> RecentRunsAsync(int take, CancellationToken ct) =>
        await _db.CryptoRecommendationRuns.AsNoTracking().OrderByDescending(r => r.CandleDate).Take(take).ToListAsync(ct);
}
