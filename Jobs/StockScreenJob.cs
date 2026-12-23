using dotnetApp.Application.Services.Screens;
using dotnetApp.Domain.Common;
using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Jobs;

/// <summary>
/// After each trading day's close, checks saved screens that have alerts on and notifies about stocks
/// that newly match. Each screen is checked once a day (<c>LastEvaluatedAt</c>).
/// </summary>
public class StockScreenJob : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>Half an hour after the 14:30 close, so the closing prices are in.</summary>
    private static readonly TimeOnly CheckAfter = new(15, 0);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<StockScreenJob> _logger;
    private readonly bool _enabled;

    public StockScreenJob(IServiceScopeFactory scopeFactory, ILogger<StockScreenJob> logger, IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _enabled = configuration.GetValue("StockScreens:AlertsEnabled", true);
    }

    /// <summary>Whether today's check may run: after 15:00 Colombo on a day the CSE traded.</summary>
    public static bool ShouldCheck(DateTime colomboNow, bool isTradingDay, bool isOpen, DateTime statusUpdatedColombo) =>
        TimeOnly.FromDateTime(colomboNow) >= CheckAfter &&
        isTradingDay && !isOpen &&
        statusUpdatedColombo.Date == colomboNow.Date;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            _logger.LogInformation("StockScreenJob disabled (StockScreens__AlertsEnabled=false).");
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var status = await db.MarketStatus.AsNoTracking().FirstOrDefaultAsync(stoppingToken);
                    if (status == null ||
                        !ShouldCheck(ColomboTime.Now, status.IsTradingDay, status.IsOpen, status.UpdatedAt + ColomboTime.Offset))
                        continue;

                    await scope.ServiceProvider.GetRequiredService<StockScreenService>().EvaluateAlertsAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "StockScreenJob pass failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
