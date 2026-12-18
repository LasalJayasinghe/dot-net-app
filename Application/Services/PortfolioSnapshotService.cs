using dotnetApp.Domain.Common;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Application.Services;

/// <summary>
/// Captures point-in-time valuations of every user's portfolios so the UI can graph how
/// portfolio value moves over time, and reads those series back. Net worth and non-stock
/// portfolios are captured hourly; Stocks (CSE) portfolios every 15 minutes, only while the
/// CSE is open.
/// </summary>
public class PortfolioSnapshotService
{
    /// <summary>Snapshots older than this are pruned on each capture cycle.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(365);

    private readonly AppDbContext _db;
    private readonly PortfolioService _portfolioService;
    private readonly ILogger<PortfolioSnapshotService> _logger;

    public PortfolioSnapshotService(
        AppDbContext db,
        PortfolioService portfolioService,
        ILogger<PortfolioSnapshotService> logger)
    {
        _db               = db;
        _portfolioService = portfolioService;
        _logger           = logger;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // CSE session
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>How often Stocks (CSE) portfolios are captured while the market is open.</summary>
    public static readonly TimeSpan CseInterval = TimeSpan.FromMinutes(15);

    // Stocks portfolios are captured on each quarter-hour of the CSE session (CseSession, Colombo time),
    // plus one closing capture a quarter-hour after the bell so each session ends on its close.
    private static readonly TimeSpan CseOpen           = CseSession.Open.ToTimeSpan();
    private static readonly TimeSpan CseClose          = CseSession.Close.ToTimeSpan();
    private static readonly TimeSpan CseClosingCapture = CseClose + CseInterval;

    /// <summary>
    /// AlertJob refreshes the saved CSE status every 5 min while open and every 15 min while closed.
    /// Older than this means that feed has stopped, so its open/closed answer is not trusted.
    /// </summary>
    private static readonly TimeSpan MarketStatusMaxAge = TimeSpan.FromMinutes(30);

    /// <summary>
    /// True when Stocks portfolios should be captured at this quarter-hour: a weekday inside the CSE
    /// session while CSE reports the market open, or the closing capture on a day the market did open.
    /// Using CSE's own status (saved by AlertJob) is what skips poya and other public holidays.
    /// </summary>
    public async Task<bool> IsCseCaptureSlotAsync(DateTime slotUtc, CancellationToken ct = default)
    {
        // Off-session slots (most of them) need no database read.
        if (!IsCseCaptureWindow(slotUtc, out _)) return false;

        var status = await _db.MarketStatus.AsNoTracking().FirstOrDefaultAsync(ct);
        return IsCseCaptureSlot(slotUtc, status, DateTime.UtcNow);
    }

    /// <summary>The decision behind <see cref="IsCseCaptureSlotAsync"/>, free of I/O so it can be unit-tested.</summary>
    public static bool IsCseCaptureSlot(DateTime slotUtc, MarketStatus? status, DateTime nowUtc)
    {
        if (!IsCseCaptureWindow(slotUtc, out var inSession)) return false;
        if (status is null) return false;

        var updatedAt = DateTime.SpecifyKind(status.UpdatedAt, DateTimeKind.Utc);
        if (nowUtc - updatedAt > MarketStatusMaxAge) return false;

        return inSession ? status.IsOpen : status.IsTradingDay;
    }

    /// <summary>A weekday quarter-hour inside the session (<paramref name="inSession"/>) or the closing capture.</summary>
    private static bool IsCseCaptureWindow(DateTime slotUtc, out bool inSession)
    {
        inSession = false;
        var colombo = slotUtc + ColomboTime.Offset;
        if (colombo.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;

        var time = colombo.TimeOfDay;
        inSession = time >= CseOpen && time <= CseClose;
        return inSession || time == CseClosingCapture;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Capture
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes snapshots for every user that owns a relevant portfolio. Either bucket may be null
    /// to skip that series:
    ///   • <paramref name="hourlyBucket"/>: the aggregated net worth plus every non-Stocks portfolio;
    ///   • <paramref name="cseBucket"/>: every Stocks (CSE) portfolio — only passed while the market is open.
    /// Idempotent per bucket: re-running overwrites that bucket's rows rather than duplicating them.
    /// </summary>
    public async Task<int> CaptureAsync(DateTime? hourlyBucket, DateTime? cseBucket, CancellationToken ct = default)
    {
        if (hourlyBucket is null && cseBucket is null) return 0;

        var owners = _db.Portfolios.AsNoTracking();
        if (hourlyBucket is null)
            owners = owners.Where(p => p.Type == PortfolioType.Stocks);

        var userIds = await owners
            .Select(p => p.UserId)
            .Distinct()
            .ToListAsync(ct);

        var written = 0;
        foreach (var userId in userIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                written += await CaptureUserAsync(userId, hourlyBucket, cseBucket, ct);
            }
            catch (Exception ex)
            {
                // One bad user must not abort the whole cycle.
                _logger.LogError(ex, "Failed to snapshot portfolios for user {UserId}", userId);
            }
        }

        if (hourlyBucket.HasValue)
            await PruneAsync(ct);
        return written;
    }

    /// <summary>Captures a single user's snapshots for the given buckets (see <see cref="CaptureAsync"/>).</summary>
    public async Task<int> CaptureUserAsync(
        string userId, DateTime? hourlyBucket, DateTime? cseBucket, CancellationToken ct = default)
    {
        var netWorth = await _portfolioService.GetNetWorthAsync(userId);
        if (netWorth.Portfolios.Count == 0) return 0;

        var usdtToLkr = netWorth.UsdtToLkrRate;

        // One query for every row this cycle may overwrite, instead of one lookup per portfolio.
        var buckets = new List<DateTime>(2);
        if (hourlyBucket.HasValue) buckets.Add(hourlyBucket.Value);
        if (cseBucket.HasValue && cseBucket != hourlyBucket) buckets.Add(cseBucket.Value);
        var existingRows = await _db.PortfolioSnapshots
            .Where(s => s.UserId == userId && buckets.Contains(s.CapturedAt))
            .ToListAsync(ct);

        var written = 0;
        var skipped = 0;

        foreach (var p in netWorth.Portfolios)
        {
            // A portfolio that holds something but prices at zero means the price feed
            // was unavailable (e.g. the Binance socket has not warmed up yet). Recording
            // that would punch a false crash into the graph, so skip it this cycle.
            // HoldingsValue, not TotalValue: cash would mask a missing price feed.
            // Counted for every portfolio, because the net-worth row below needs all of them.
            if ((p.HoldingCount > 0 && p.HoldingsValue <= 0) || p.RateToLkr <= 0)
            {
                skipped++;
                continue;
            }

            // Stocks portfolios follow the CSE session; everything else follows the hourly series.
            var bucket = p.Type == nameof(PortfolioType.Stocks) ? cseBucket : hourlyBucket;
            if (bucket is null) continue;

            // Same rates the net worth used (general FX: LKR, USDT, USD, …).
            var toLkr  = p.RateToLkr;
            var toUsdt = p.RateToUsdt;

            Upsert(existingRows, new PortfolioSnapshot
            {
                UserId             = userId,
                PortfolioId        = p.Id,
                CapturedAt         = bucket.Value,
                TotalValueLkr      = p.TotalValue * toLkr,
                TotalValueUsdt     = p.TotalValue * toUsdt,
                TotalProfitLossLkr = p.TotalProfitLoss * toLkr,
                TotalProfitLossUsdt = p.TotalProfitLoss * toUsdt,
                UsdtToLkrRate      = usdtToLkr,
                HoldingCount       = p.HoldingCount
            });
            written++;
        }

        // Net worth stays on the hourly series, around the clock: its crypto part keeps moving
        // even when the CSE is closed. A CSE-only cycle writes no net-worth row.
        // Only record the aggregate when every portfolio priced successfully — a partial
        // total would look like a sudden drop in net worth rather than a missing feed.
        if (hourlyBucket.HasValue && skipped == 0)
        {
            Upsert(existingRows, new PortfolioSnapshot
            {
                UserId              = userId,
                PortfolioId         = null,
                CapturedAt          = hourlyBucket.Value,
                TotalValueLkr       = netWorth.TotalNetWorthLkr,
                TotalValueUsdt      = netWorth.TotalNetWorthUsdt,
                TotalProfitLossLkr  = netWorth.TotalProfitLossLkr,
                TotalProfitLossUsdt = netWorth.TotalProfitLossUsdt,
                UsdtToLkrRate       = usdtToLkr,
                HoldingCount        = netWorth.Portfolios.Sum(p => p.HoldingCount)
            });
            written++;
        }
        else if (hourlyBucket.HasValue)
        {
            _logger.LogWarning(
                "Skipped net-worth snapshot for user {UserId}: {Count} portfolio(s) priced at zero.",
                userId, skipped);
        }

        await _db.SaveChangesAsync(ct);
        return written;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Read
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the value series for a user's net worth (portfolioId == null) or a single
    /// portfolio. Long ranges are down-sampled to one point per day (the day's last
    /// snapshot) to keep the payload small.
    /// Stocks portfolios are captured only during the CSE session, so for them 1D means the
    /// latest session (the Colombo day of the newest snapshot) rather than the last 24 hours,
    /// which outside market hours would be mostly empty.
    /// </summary>
    public async Task<PortfolioHistoryDto> GetHistoryAsync(
        string userId, int? portfolioId, string range, CancellationToken ct = default)
    {
        var normalized = (range ?? "1M").Trim().ToUpperInvariant();
        var window     = RangeToWindow(normalized);
        var daily      = normalized is "3M" or "1Y" or "ALL";

        var marketHours = portfolioId.HasValue && await _db.Portfolios
            .AsNoTracking()
            .AnyAsync(p => p.Id == portfolioId.Value && p.UserId == userId && p.Type == PortfolioType.Stocks, ct);

        var query = _db.PortfolioSnapshots
            .AsNoTracking()
            .Where(s => s.UserId == userId);

        query = portfolioId.HasValue
            ? query.Where(s => s.PortfolioId == portfolioId.Value)
            : query.Where(s => s.PortfolioId == null);

        if (marketHours && normalized == "1D")
        {
            var latest = await query.MaxAsync(s => (DateTime?)s.CapturedAt, ct);
            if (latest.HasValue)
            {
                // Midnight Colombo time of the newest snapshot's day, expressed in UTC.
                var sessionDayStart = (latest.Value + ColomboTime.Offset).Date - ColomboTime.Offset;
                query = query.Where(s => s.CapturedAt >= sessionDayStart);
            }
        }
        else if (window.HasValue)
        {
            var from = DateTime.UtcNow - window.Value;
            query = query.Where(s => s.CapturedAt >= from);
        }

        var rows = await query.OrderBy(s => s.CapturedAt).ToListAsync(ct);

        if (daily)
        {
            rows = rows
                .GroupBy(s => s.CapturedAt.Date)
                .Select(g => g.OrderBy(s => s.CapturedAt).Last())
                .OrderBy(s => s.CapturedAt)
                .ToList();
        }

        var points = rows.Select(s => new PortfolioHistoryPointDto
        {
            CapturedAt      = DateTime.SpecifyKind(s.CapturedAt, DateTimeKind.Utc),
            ValueLkr        = Math.Round(s.TotalValueLkr, 4),
            ValueUsdt       = Math.Round(s.TotalValueUsdt, 4),
            ProfitLossLkr   = Math.Round(s.TotalProfitLossLkr, 4),
            ProfitLossUsdt  = Math.Round(s.TotalProfitLossUsdt, 4)
        }).ToList();

        var start = points.Count > 0 ? points[0].ValueLkr : 0m;
        var end   = points.Count > 0 ? points[^1].ValueLkr : 0m;

        decimal? benchmarkChange = null;
        if (marketHours && daily && points.Count >= 2 && start > 0)
            benchmarkChange = await AttachAspiBenchmarkAsync(points, start, ct);

        return new PortfolioHistoryDto
        {
            Range          = normalized,
            PortfolioId    = portfolioId,
            Interval       = daily ? "day" : marketHours ? "15min" : "hour",
            MarketHours    = marketHours,
            Benchmark      = benchmarkChange.HasValue ? "ASPI" : null,
            BenchmarkChangePercent = benchmarkChange,
            StartValueLkr  = start,
            EndValueLkr    = end,
            ChangeLkr      = Math.Round(end - start, 4),
            ChangePercent  = start > 0 ? Math.Round(((end - start) / start) * 100, 2) : 0m,
            Points         = points
        };
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Private helpers
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fills <see cref="PortfolioHistoryPointDto.BenchmarkLkr"/>: the start value scaled by the ASPI's move,
    /// using each point's latest ASPI close on or before that day (stored by CseHistoryJob). Returns the
    /// ASPI's % change over the range, or null (and leaves the points untouched) if there is no ASPI history.
    /// </summary>
    private async Task<decimal?> AttachAspiBenchmarkAsync(
        List<PortfolioHistoryPointDto> points, decimal startValue, CancellationToken ct)
    {
        // UTC date: a session's snapshots fall on the same UTC day, and older hourly rows taken overnight
        // (e.g. 23:00 UTC) still show that day's close.
        var first = DateOnly.FromDateTime(points[0].CapturedAt);
        var last  = DateOnly.FromDateTime(points[^1].CapturedAt);

        var closes = await _db.CseIndexDaily
            .AsNoTracking()
            .Where(i => i.IndexCode == "ASPI" && i.TradeDate >= first.AddDays(-10) && i.TradeDate <= last)
            .OrderBy(i => i.TradeDate)
            .Select(i => new { i.TradeDate, i.Close })
            .ToListAsync(ct);
        if (closes.Count == 0) return null;

        decimal? AsOf(DateOnly day)
        {
            decimal? found = null;
            foreach (var c in closes)
            {
                if (c.TradeDate > day) break;
                found = c.Close;
            }
            return found;
        }

        var baseClose = AsOf(first);
        if (baseClose is not > 0) return null;

        foreach (var p in points)
        {
            var close = AsOf(DateOnly.FromDateTime(p.CapturedAt));
            p.BenchmarkLkr = close.HasValue ? Math.Round(startValue * close.Value / baseClose.Value, 4) : null;
        }

        var lastClose = AsOf(last) ?? baseClose.Value;
        return Math.Round((lastClose - baseClose.Value) / baseClose.Value * 100, 2);
    }

    /// <summary>Updates the matching row from <paramref name="existingRows"/> (tracked), or adds a new one.</summary>
    private void Upsert(List<PortfolioSnapshot> existingRows, PortfolioSnapshot snapshot)
    {
        var existing = existingRows.FirstOrDefault(s =>
            s.PortfolioId == snapshot.PortfolioId && s.CapturedAt == snapshot.CapturedAt);

        if (existing == null)
        {
            _db.PortfolioSnapshots.Add(snapshot);
            return;
        }

        existing.TotalValueLkr       = snapshot.TotalValueLkr;
        existing.TotalValueUsdt      = snapshot.TotalValueUsdt;
        existing.TotalProfitLossLkr  = snapshot.TotalProfitLossLkr;
        existing.TotalProfitLossUsdt = snapshot.TotalProfitLossUsdt;
        existing.UsdtToLkrRate       = snapshot.UsdtToLkrRate;
        existing.HoldingCount        = snapshot.HoldingCount;
    }

    private async Task PruneAsync(CancellationToken ct)
    {
        var cutoff  = DateTime.UtcNow - Retention;
        var deleted = await _db.PortfolioSnapshots
            .Where(s => s.CapturedAt < cutoff)
            .ExecuteDeleteAsync(ct);

        if (deleted > 0)
            _logger.LogInformation("Pruned {Count} portfolio snapshot(s) older than {Cutoff:u}.", deleted, cutoff);
    }

    public static DateTime TruncateToHour(DateTime utc)
        => new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc);

    /// <summary>Rounds a UTC time down to a multiple of <paramref name="step"/> (e.g. the quarter-hour).</summary>
    public static DateTime Truncate(DateTime utc, TimeSpan step)
        => new(utc.Ticks - (utc.Ticks % step.Ticks), DateTimeKind.Utc);

    private static TimeSpan? RangeToWindow(string range) => range switch
    {
        "1D"  => TimeSpan.FromDays(1),
        "1W"  => TimeSpan.FromDays(7),
        "1M"  => TimeSpan.FromDays(30),
        "3M"  => TimeSpan.FromDays(90),
        "1Y"  => TimeSpan.FromDays(365),
        "ALL" => null,
        _     => TimeSpan.FromDays(30)
    };
}
