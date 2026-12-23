using dotnetApp.Application.Services.Briefing;
using dotnetApp.Domain.Common;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Jobs;

/// <summary>
/// Sends each user's morning briefing at their chosen Colombo time (checked every minute).
/// A briefing is claimed by stamping <c>LastSentOn</c> before it is built, so a restart or a
/// second instance never sends the same day twice.
/// </summary>
public class DailyBriefingJob : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>Lets the price feeds warm up so the first briefing after a restart has prices.</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DailyBriefingJob> _logger;
    private readonly bool _enabled;

    public DailyBriefingJob(IServiceScopeFactory scopeFactory, ILogger<DailyBriefingJob> logger, IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _enabled = configuration.GetValue("DailyBriefing:Enabled", true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            _logger.LogInformation("DailyBriefingJob disabled (DailyBriefing__Enabled=false).");
            return;
        }

        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = scope.ServiceProvider.GetRequiredService<DailyBriefingService>();

            var now = ColomboTime.Now;
            var today = DateOnly.FromDateTime(now);

            var candidates = await db.DailyBriefingSettings.AsNoTracking()
                .Where(s => s.Enabled && (s.LastSentOn == null || s.LastSentOn != today))
                .ToListAsync(ct);

            foreach (var settings in candidates.Where(s => DailyBriefingService.IsDue(s, now)))
            {
                // Claim today's briefing; if another pass already did, the update touches no row.
                var claimed = await db.DailyBriefingSettings
                    .Where(s => s.Id == settings.Id && (s.LastSentOn == null || s.LastSentOn != today))
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastSentOn, today), ct);
                if (claimed == 0) continue;

                try
                {
                    await service.SendAsync(settings, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Daily briefing for {UserId} failed.", settings.UserId);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "DailyBriefingJob pass failed.");
        }
    }
}
