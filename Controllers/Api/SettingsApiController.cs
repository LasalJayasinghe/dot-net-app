using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using dotnetApp.Infrastructure.Data;
using dotnetApp.Application.Services;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Controllers.Api;

[ApiController]
[Route("api/settings")]
[Authorize]
public class SettingsApiController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly BinanceP2pService _p2pService;

    // Per-user preferences, in memory (reset on restart). Concurrent: requests from different users
    // write at the same time, which can corrupt a plain Dictionary.
    public static readonly ConcurrentDictionary<string, UserSettingsDto> Store = new();

    /// <summary>The manual P2P sync calls Binance; one call per this interval is plenty for a daily rate.</summary>
    private static readonly TimeSpan SyncCooldown = TimeSpan.FromMinutes(1);
    private static long _lastSyncTicks;

    public SettingsApiController(AppDbContext db, BinanceP2pService p2pService)
    {
        _db = db;
        _p2pService = p2pService;
    }

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        var settings = Store.GetOrAdd(userId, _ => new UserSettingsDto
        {
            EmailNotifications = true,
            PriceAlerts = true,
            TwoFactorAuthentication = false,
        });

        var usdtToLkr = await _db.CurrencyExchangeRates.FirstOrDefaultAsync(r => r.FromCurrency == "USDT" && r.ToCurrency == "LKR");
        var lkrToUsdt = await _db.CurrencyExchangeRates.FirstOrDefaultAsync(r => r.FromCurrency == "LKR" && r.ToCurrency == "USDT");

        // If rate is missing or older than 24 hours (once a day), auto refresh from Binance P2P
        if (usdtToLkr == null || (DateTime.UtcNow - usdtToLkr.LastUpdated).TotalHours > 24)
        {
            var (rateUsdtLkr, rateLkrUsdt) = await _p2pService.FetchAndUpdateUsdtLkrRateAsync();
            settings.UsdtToLkrRate = rateUsdtLkr;
            settings.LkrToUsdtRate = rateLkrUsdt;
        }
        else
        {
            settings.UsdtToLkrRate = usdtToLkr.Rate;
            settings.LkrToUsdtRate = lkrToUsdt?.Rate ?? (1m / usdtToLkr.Rate);
        }

        return Ok(settings);
    }

    [HttpPost("sync-exchange-rate")]
    public async Task<IActionResult> SyncExchangeRate()
    {
        // Shared rate, shared cooldown: repeated clicks (from any user) return the stored rate instead
        // of calling Binance again.
        var last = new DateTime(Interlocked.Read(ref _lastSyncTicks), DateTimeKind.Utc);
        if (DateTime.UtcNow - last < SyncCooldown)
        {
            var stored = await _db.CurrencyExchangeRates.AsNoTracking()
                .FirstOrDefaultAsync(r => r.FromCurrency == "USDT" && r.ToCurrency == "LKR");
            var storedBack = await _db.CurrencyExchangeRates.AsNoTracking()
                .FirstOrDefaultAsync(r => r.FromCurrency == "LKR" && r.ToCurrency == "USDT");
            return Ok(new
            {
                message = "The rate was synced moments ago.",
                usdtToLkrRate = stored?.Rate ?? 0m,
                lkrToUsdtRate = storedBack?.Rate ?? 0m,
                lastUpdated = stored?.LastUpdated ?? last
            });
        }
        Interlocked.Exchange(ref _lastSyncTicks, DateTime.UtcNow.Ticks);

        var (usdtToLkr, lkrToUsdt) = await _p2pService.FetchAndUpdateUsdtLkrRateAsync();
        return Ok(new
        {
            message = "USDT/LKR exchange rate successfully synced from Binance P2P API.",
            usdtToLkrRate = usdtToLkr,
            lkrToUsdtRate = lkrToUsdt,
            lastUpdated = DateTime.UtcNow
        });
    }

    [HttpPut]
    public async Task<IActionResult> Update([FromBody] UserSettingsDto input)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { message = "Invalid token - user id missing" });

        var usdtToLkr = await _db.CurrencyExchangeRates.FirstOrDefaultAsync(r => r.FromCurrency == "USDT" && r.ToCurrency == "LKR");
        var lkrToUsdt = await _db.CurrencyExchangeRates.FirstOrDefaultAsync(r => r.FromCurrency == "LKR" && r.ToCurrency == "USDT");

        var normalized = new UserSettingsDto
        {
            EmailNotifications = input.EmailNotifications,
            PriceAlerts = input.PriceAlerts,
            TwoFactorAuthentication = input.TwoFactorAuthentication,
            UsdtToLkrRate = usdtToLkr?.Rate ?? 0m,
            LkrToUsdtRate = lkrToUsdt?.Rate ?? 0m
        };

        // The USDT/LKR rate is one row shared by every user's valuations, so only an admin may set it.
        // Anyone else saves their preferences and gets the current rate back unchanged.
        var rateChanged = input.UsdtToLkrRate != normalized.UsdtToLkrRate || input.LkrToUsdtRate != normalized.LkrToUsdtRate;
        if (!rateChanged || !User.IsInRole("Admin"))
        {
            Store[userId] = normalized;
            return Ok(normalized);
        }

        if (input.UsdtToLkrRate <= 0 || input.LkrToUsdtRate <= 0)
            return BadRequest(new { message = "Exchange rates must be greater than 0." });

        normalized.UsdtToLkrRate = input.UsdtToLkrRate;
        normalized.LkrToUsdtRate = input.LkrToUsdtRate;
        Store[userId] = normalized;

        // Update DB
        if (usdtToLkr == null) {
            _db.CurrencyExchangeRates.Add(new CurrencyExchangeRate { FromCurrency = "USDT", ToCurrency = "LKR", Rate = input.UsdtToLkrRate, LastUpdated = DateTime.UtcNow });
        } else {
            usdtToLkr.Rate = input.UsdtToLkrRate;
            usdtToLkr.LastUpdated = DateTime.UtcNow;
        }

        if (lkrToUsdt == null) {
            _db.CurrencyExchangeRates.Add(new CurrencyExchangeRate { FromCurrency = "LKR", ToCurrency = "USDT", Rate = input.LkrToUsdtRate, LastUpdated = DateTime.UtcNow });
        } else {
            lkrToUsdt.Rate = input.LkrToUsdtRate;
            lkrToUsdt.LastUpdated = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();

        return Ok(normalized);
    }

    public class UserSettingsDto
    {
        public bool EmailNotifications { get; set; }
        public bool PriceAlerts { get; set; }
        public bool TwoFactorAuthentication { get; set; }
        public decimal UsdtToLkrRate { get; set; }
        public decimal LkrToUsdtRate { get; set; }
    }
}
