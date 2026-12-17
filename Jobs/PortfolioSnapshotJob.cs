using System;
using System.Threading;
using System.Threading.Tasks;
using dotnetApp.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace dotnetApp.Jobs;

/// <summary>
/// Records portfolio valuations so the dashboard can graph how portfolio value moves over time.
/// The job wakes on every quarter-hour (UTC, which is also a Colombo quarter-hour):
///   • on the top of each hour: net worth plus every Crypto / Metals / Forex portfolio, around the clock;
///   • on each quarter-hour while the CSE is open (plus one closing capture after the bell): Stocks portfolios.
/// Stocks portfolios are not captured outside the session — their value cannot move then, and those
/// flat points are what turned the CSE graph into a heartbeat.
/// </summary>
public class PortfolioSnapshotJob : BackgroundService
{
    private static readonly TimeSpan Tick = PortfolioSnapshotService.CseInterval;

    /// <summary>
    /// Gives the live price feeds (Binance socket, CSE polling job) time to warm up
    /// before the first capture, so the opening data point is not a false zero.
    /// </summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PortfolioSnapshotJob> _logger;

    public PortfolioSnapshotJob(IServiceScopeFactory scopeFactory, ILogger<PortfolioSnapshotJob> logger)
    {
        _scopeFactory = scopeFactory;
        _logger       = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "PortfolioSnapshotJob started — hourly net worth / non-stock portfolios, every {Minutes} min for Stocks while the CSE is open.",
            Tick.TotalMinutes);

        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            await CaptureAsync(DateTime.UtcNow, isStartup: true, stoppingToken);

            // Sleep to each quarter-hour boundary rather than using a PeriodicTimer, so the
            // schedule never drifts off the boundaries the graph's x-axis is built on.
            var lastSlot = DateTime.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                var now  = DateTime.UtcNow;
                var slot = PortfolioSnapshotService.Truncate(now, Tick) + Tick;
                if (slot <= lastSlot) slot = lastSlot + Tick; // a delay that woke a hair early

                var wait = slot - now;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, stoppingToken);

                lastSlot = slot;
                await CaptureAsync(slot, isStartup: false, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task CaptureAsync(DateTime slotUtc, bool isStartup, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<PortfolioSnapshotService>();

            // Hourly series: on the top of the hour, and once at startup (overwrites the current hour's rows).
            DateTime? hourlyBucket = isStartup || slotUtc.Minute == 0
                ? PortfolioSnapshotService.TruncateToHour(slotUtc)
                : null;

            var cseSlot = PortfolioSnapshotService.Truncate(slotUtc, Tick);
            DateTime? cseBucket = await service.IsCseCaptureSlotAsync(cseSlot, ct) ? cseSlot : null;

            if (hourlyBucket is null && cseBucket is null) return;

            var written = await service.CaptureAsync(hourlyBucket, cseBucket, ct);
            _logger.LogInformation(
                "Portfolio snapshot cycle complete (hourly: {Hourly}, CSE: {Cse}) — wrote {Count} row(s).",
                hourlyBucket.HasValue, cseBucket.HasValue, written);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running portfolio snapshot cycle.");
        }
    }
}
