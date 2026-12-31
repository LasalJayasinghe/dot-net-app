using dotnetApp.Application.Services.Recommendations.Crypto;
using Microsoft.Extensions.Options;

namespace dotnetApp.Jobs;

/// <summary>
/// Runs <see cref="CryptoRecommendationService"/> every 5 minutes. Crypto trades around the clock, so each
/// pass alerts on saved picks from live Binance prices. Once a day, shortly after Binance's daily candle
/// closes at 00:00 UTC, it grades the saved picks and makes the next ones. Nothing is ever traded.
/// </summary>
public class CryptoRecommendationJob : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(4);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CryptoRecommendationJob> _logger;
    private readonly bool _enabled;

    public CryptoRecommendationJob(IServiceScopeFactory scopeFactory, ILogger<CryptoRecommendationJob> logger, IOptions<CryptoRecommendationOptions> options)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _enabled = options.Value.Enabled;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            _logger.LogInformation("CryptoRecommendationJob disabled (CryptoRecommendations__Enabled=false).");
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
            var service = scope.ServiceProvider.GetRequiredService<CryptoRecommendationService>();

            var sent = await service.SendPickAlertsAsync(ct);
            if (sent > 0) _logger.LogInformation("Sent {Count} crypto pick alert(s).", sent);

            if (await service.IsRunDueAsync(DateTime.UtcNow, ct))
            {
                var result = await service.RunLatestAsync(force: false, ct);
                if (!result.Ran) _logger.LogInformation("Crypto recommendations not run yet: {Note}", result.Note);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "CryptoRecommendationJob pass failed.");
        }
    }
}
