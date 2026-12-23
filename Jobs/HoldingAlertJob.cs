using dotnetApp.Application.Services.HoldingAlerts;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Jobs;

/// <summary>
/// Runs <see cref="HoldingAlertService"/> every few minutes. CSE price checks (daily move, volume,
/// 52-week range) only run while the market is open, using the prices <see cref="AlertJob"/> keeps
/// fresh; crypto moves, dividends and news are checked around the clock.
/// </summary>
public class HoldingAlertJob : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>Let AlertJob load the market board and status before the first pass.</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HoldingAlertJob> _logger;
    private readonly bool _enabled;

    public HoldingAlertJob(IServiceScopeFactory scopeFactory, ILogger<HoldingAlertJob> logger, IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _enabled = configuration.GetValue("HoldingAlerts:Enabled", true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            _logger.LogInformation("HoldingAlertJob disabled (HoldingAlerts__Enabled=false).");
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
            var service = scope.ServiceProvider.GetRequiredService<HoldingAlertService>();

            var status = await db.MarketStatus.AsNoTracking().FirstOrDefaultAsync(ct);
            await service.EvaluateAsync(status?.IsOpen ?? false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "HoldingAlertJob pass failed.");
        }
    }
}
