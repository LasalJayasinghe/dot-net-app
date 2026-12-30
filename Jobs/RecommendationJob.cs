using dotnetApp.Application.Services.Recommendations;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace dotnetApp.Jobs;

/// <summary>
/// Runs <see cref="RecommendationService"/> every 5 minutes. While the CSE is open it alerts on saved
/// picks. Once a session's closing prices are recorded (by <see cref="CseHistoryJob"/>) it grades the
/// saved picks and makes the next ones, once per session. Nothing is ever traded.
/// </summary>
public class RecommendationJob : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RecommendationJob> _logger;
    private readonly bool _enabled;

    public RecommendationJob(IServiceScopeFactory scopeFactory, ILogger<RecommendationJob> logger, IOptions<RecommendationOptions> options)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _enabled = options.Value.Enabled;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            _logger.LogInformation("RecommendationJob disabled (Recommendations__Enabled=false).");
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
            var service = scope.ServiceProvider.GetRequiredService<RecommendationService>();

            var status = await db.MarketStatus.AsNoTracking().FirstOrDefaultAsync(ct);
            if (status?.IsOpen == true)
            {
                var sent = await service.SendPickAlertsAsync(ct);
                if (sent > 0) _logger.LogInformation("Sent {Count} pick alert(s).", sent);
                return;
            }

            await service.RunLatestSessionAsync(force: false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "RecommendationJob pass failed.");
        }
    }
}
