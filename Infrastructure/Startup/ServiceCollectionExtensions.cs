using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using dotnetApp.Application.Interface;
using dotnetApp.Application.Services;
using dotnetApp.Application.Services.NewsProviders;
using dotnetApp.Application.Trading.Engine;
using dotnetApp.Controllers.Api;
using dotnetApp.Infrastructure.Data;
using dotnetApp.Infrastructure.Repositories;
using dotnetApp.Jobs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;

namespace dotnetApp.Infrastructure.Startup;

/// <summary>
/// Service registration for the API, grouped by area so Program.cs reads as a table of contents.
/// Each method holds exactly what used to sit inline in Program.cs, in the same order.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// EF Core on MySQL plus the /health check. Returns false when MySQL is unreachable in Development,
    /// in which case the caller skips migrations and seeding (every other environment fails fast).
    /// </summary>
    public static bool AddDatabase(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        // ServerVersion.AutoDetect opens a connection, so it fails when MySQL is not running. Detect once at
        // startup: in Development, fall back to the version the deploy stack runs (mysql:8.4 in
        // deploy/docker-compose.yml) so the API can run without a database.
        var connectionString = config.GetConnectionString("DefaultConnection");
        var databaseAvailable = true;
        ServerVersion serverVersion;
        try
        {
            serverVersion = ServerVersion.AutoDetect(connectionString);
        }
        catch (Exception ex) when (env.IsDevelopment())
        {
            databaseAvailable = false;
            serverVersion = new MySqlServerVersion(new Version(8, 4, 0));
            Log.Warning("MySQL is not reachable ({Error}). Starting without a database: migrations and role seeding are skipped, and database-backed routes will fail.", ex.Message);
        }

        services.AddDbContext<AppDbContext>(options => options.UseMySql(connectionString, serverVersion));

        // Always registered so MapHealthChecks works; the MySQL probe only when there is a connection string.
        var health = services.AddHealthChecks();
        if (connectionString != null)
        {
            health.AddMySql(connectionString);
        }

        return databaseAvailable;
    }

    /// <summary>CSE and Binance feeds, world markets, FX, fundamentals and the trading desk.</summary>
    public static IServiceCollection AddMarketData(this IServiceCollection services)
    {
        services.AddHttpClient<StockService>(client =>
        {
            // cse.lk occasionally hangs; the default 100s timeout would stall AlertJob's polling loop.
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.cse.lk");
        });

        // Permanent CSE daily price history (CseHistoryJob): same cse.lk headers, longer timeout for chart pulls.
        services.AddSingleton<CseHistoryStatus>();
        services.AddHttpClient<CseHistoryService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.cse.lk");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.cse.lk/");
        });

        services.AddScoped<StockRepository>();
        services.AddScoped<dotnetApp.Application.Services.MarketPriceResolver>();

        services.AddSingleton<BinanceService>();

        // Crypto Dashboard services
        services.AddScoped<ICryptoMarketService, CryptoMarketService>();
        services.AddScoped<IAiMarketSummaryService, AiMarketSummaryService>();

        // Binance P2P rate sync (ExchangeRateJob)
        services.AddHttpClient<BinanceP2pService>();

        // World markets (US, Asia, gold/silver/oil, VIX/DXY) for the dashboard — shared 5-minute cache.
        services.AddHttpClient<IGlobalMarketProvider, dotnetApp.Application.Services.MarketProviders.YahooFinanceMarketProvider>(client =>
        {
            client.BaseAddress = new Uri("https://query1.finance.yahoo.com/");
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        });
        services.AddSingleton<GlobalMarketStore>();
        services.AddScoped<GlobalMarketService>();
        // General FX (LKR / USDT / USD / EUR …) for net worth and Gold & Silver / Forex portfolios.
        services.AddScoped<dotnetApp.Application.Services.Assets.FxRateService>();
        services.AddScoped<dotnetApp.Application.Services.Assets.DashboardService>();

        // CSE fundamentals (NAV, P/BV, trailing EPS, P/E, ROE…) read from interim-report PDFs on cdn.cse.lk.
        services.AddHttpClient<dotnetApp.Application.Services.Fundamentals.CseFundamentalsService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(120); // report PDFs run to ~1 MB
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, application/pdf, */*");
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.cse.lk");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.cse.lk/");
        });

        // Trading desk: intraday ASPI series (written by AlertJob) and the desk's aggregation service.
        services.AddSingleton<dotnetApp.Application.Services.Desk.MarketIntradayStore>();
        services.AddScoped<dotnetApp.Application.Services.Desk.DeskService>();

        // Named HttpClient for Binance REST API — no API keys needed for public endpoints
        services.AddHttpClient("binance", client =>
        {
            client.BaseAddress = new Uri("https://api.binance.com");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        return services;
    }

    /// <summary>Portfolios, profiles, alerts and the value-over-time snapshots.</summary>
    public static IServiceCollection AddPortfolios(this IServiceCollection services)
    {
        services.AddScoped<AlertRepository>();
        services.AddScoped<ProfileRepository>();
        services.AddScoped<AlertService>();
        services.AddScoped<TokenService>();
        services.AddScoped<IPortfolioFileSyncService, PortfolioFileSyncService>();
        services.AddScoped<dotnetApp.Application.Services.PortfolioService>();
        services.AddScoped<dotnetApp.Application.Services.PortfolioInsightsService>();
        services.AddScoped<dotnetApp.Application.Services.PortfolioSnapshotService>();
        services.AddScoped<dotnetApp.Application.Services.HoldingAlerts.HoldingAlertService>();
        services.AddScoped<dotnetApp.Application.Services.Briefing.DailyBriefingService>();
        services.AddScoped<dotnetApp.Application.Services.Screens.StockScreenService>();
        services.AddScoped<dotnetApp.Application.Services.Reports.IncomeReportService>();
        services.AddOptions<dotnetApp.Application.Services.Recommendations.RecommendationOptions>()
            .BindConfiguration(dotnetApp.Application.Services.Recommendations.RecommendationOptions.Section);
        services.AddScoped<dotnetApp.Application.Services.Recommendations.RecommendationService>();
        services.AddOptions<dotnetApp.Application.Services.Recommendations.Crypto.CryptoRecommendationOptions>()
            .BindConfiguration(dotnetApp.Application.Services.Recommendations.Crypto.CryptoRecommendationOptions.Section);
        services.AddScoped<dotnetApp.Application.Services.Recommendations.Crypto.CryptoRecommendationService>();
        return services;
    }

    /// <summary>Telegram, Expo push and Brevo email.</summary>
    public static IServiceCollection AddNotifications(this IServiceCollection services, IConfiguration config)
    {
        services.AddHttpClient<TelegramService>();
        services.AddHttpClient<IPushNotificationService, PushNotificationService>();
        services.AddHttpClient<IBrevoEmailService, BrevoEmailService>();
        services.Configure<TelegramSettings>(config.GetSection("Telegram"));
        services.Configure<PushSettings>(config.GetSection("Push"));
        return services;
    }

    /// <summary>Id suffix of the fresh-start bot copies ("grid-btc" → "grid-btc-fresh"). Changing it starts new copies.</summary>
    private const string FreshCopySuffix = "fresh";

    /// <summary>
    /// Paper-trading engine: every ITradingStrategy below runs as its own bot ($1,000 paper account each,
    /// Binance fee on both sides). State: PaperTrading/{id}.json. Config: PaperTrading__FeeRate,
    /// PaperTrading__InitialBalance. The set follows the 2-/6-year backtest research
    /// (Docs/trading-engine.md → "Retired strategies"); retired classes stay for reference/backtests.
    /// </summary>
    public static IServiceCollection AddTradingEngine(this IServiceCollection services)
    {
        // One factory per bot, so each fresh-start copy below gets its own new strategy instance.
        Func<ITradingStrategy>[] bots =
        [
            () => new dotnetApp.Application.Trading.Strategies.TrendRotationStrategy(
                dotnetApp.Application.Trading.Strategies.TrendRotationSettings.Balanced),
            () => new dotnetApp.Application.Trading.Strategies.TrendRotationStrategy(
                dotnetApp.Application.Trading.Strategies.TrendRotationSettings.Calm),
            () => new dotnetApp.Application.Trading.Strategies.EmaTrendCrossStrategy(),
            () => new dotnetApp.Application.Trading.Strategies.DcaStrategy(),
            () => new dotnetApp.Application.Trading.Strategies.GridStrategy(),
            // Adaptive grid on the top-50 liquid USDT pairs (AG-1 rules; research: Docs/adaptive-grid.md). Runs beside the plain
            // BTC grid so the two can be compared on live prices. Its pairs are resolved from Binance at startup and daily.
            () => new dotnetApp.Application.Trading.Strategies.AdaptiveGridStrategy(
                dotnetApp.Application.Trading.Strategies.AdaptiveGridSettings.Default),
        ];

        foreach (var make in bots)
        {
            services.AddSingleton<ITradingStrategy>(_ => make());

            // Fresh-start copy, listed right after its original: same rules, its own $1,000 account from the day it first
            // runs (Dec 2026, after the BTC drop left the originals holding positions bought higher up). Compares the two
            // through the next bear and bull markets. State: PaperTrading/{id}-fresh.json; the originals are untouched.
            services.AddSingleton<ITradingStrategy>(_ => StrategyCopy.Create(make(), FreshCopySuffix, "fresh start"));
        }

        services.AddSingleton<TradingEngine>();
        // Backtests replay the same strategy classes over past Binance / CSE prices (on request, nothing stored).
        services.AddScoped<dotnetApp.Application.Trading.Backtest.BacktestService>();
        // Read-only bot views for outside agents (Claude Code via MCP at /mcp, REST at /api/agent/bots). Off unless
        // Agent__ApiKey (≥ 32 chars) is set.
        services.AddSingleton<dotnetApp.Application.Trading.Agent.BotReportService>();
        return services;
    }

    /// <summary>AI chat (Ollama) with its tools, and the multi-provider news pipeline it validates.</summary>
    public static IServiceCollection AddAiAndNews(this IServiceCollection services, IConfiguration config)
    {
        services.AddHttpClient<AiAgentService>(client =>
        {
            var baseUrl = config["Ollama:BaseUrl"] ?? "http://localhost:11434";
            client.BaseAddress = new Uri(baseUrl);
            var timeoutSeconds = config.GetValue<int?>("Ollama:TimeoutSeconds") ?? 300;
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        });
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetNetWorthTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetStockDataTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetBinanceTickerTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetMarketStatusTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetTopGainersTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetTopLosersTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetProfileTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetPortfolioHoldingsTool>();
        services.AddScoped<dotnetApp.Application.Services.Ai.IMcpTool, dotnetApp.Application.Services.Ai.Tools.GetMarketNewsTool>();

        // News ingestion: multi-provider pipeline
        services.AddHttpClient<WorldNewsApiProvider>();
        services.AddHttpClient<RssFeedNewsProvider>();
        services.AddTransient<INewsProvider, WorldNewsApiProvider>();
        services.AddTransient<INewsProvider, RssFeedNewsProvider>();
        services.AddScoped<NewsIngestionService>();

        // Async background news validation (Ollama LLM)
        services.AddHttpClient<NewsValidationService>();
        services.AddScoped<NewsValidationService>();
        return services;
    }

    /// <summary>
    /// Every background job, in one place. They all run inside the API process today; moving them to a
    /// separate worker later means calling only this method there (and not in the API).
    /// </summary>
    public static IServiceCollection AddBackgroundJobs(this IServiceCollection services)
    {
        services.AddHostedService(sp => sp.GetRequiredService<TradingEngine>());
        // Portfolio value snapshots (powers the portfolio-value-over-time graph)
        services.AddHostedService<PortfolioSnapshotJob>();
        services.AddHostedService<NewsIngestionJob>();
        services.AddHostedService<NewsValidationJob>();
        services.AddHostedService<ExchangeRateJob>();
        services.AddHostedService<GlobalMarketsJob>();
        services.AddHostedService<CseFundamentalsJob>();
        services.AddHostedService(sp => sp.GetRequiredService<BinanceService>());
        services.AddHostedService<AlertJob>();
        // Smarter alerts on holdings (moves, volume, 52-week range, dividends, news)
        services.AddHostedService<HoldingAlertJob>();
        // Morning portfolio briefing (Telegram + push) at each user's chosen time
        services.AddHostedService<DailyBriefingJob>();
        // Saved stock screens: daily "new matches" alerts after the CSE close
        services.AddHostedService<StockScreenJob>();
        services.AddHostedService<CseDividendJob>();
        services.AddHostedService<CseHistoryJob>();
        services.AddHostedService<RecommendationJob>();
        services.AddHostedService<CryptoRecommendationJob>();
        return services;
    }

    /// <summary>ASP.NET Identity (with lockout), permission policies and JWT bearer authentication.</summary>
    public static IServiceCollection AddIdentityAndJwt(this IServiceCollection services, IConfiguration config)
    {
        services
            .AddIdentity<ApplicationUser, IdentityRole>(options =>
            {
                // Lock an account after repeated wrong passwords, so it cannot be guessed indefinitely.
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

        services.AddAuthorization(options =>
        {
            options.AddPolicy("DashboardAccess", policy => policy.RequireClaim("permission", "dashboard.access"));
            options.AddPolicy("AlertCreate", policy => policy.RequireClaim("permission", "alert.create"));
            options.AddPolicy("AlertEdit", policy => policy.RequireClaim("permission", "alert.edit"));
            options.AddPolicy("AlertView", policy => policy.RequireClaim("permission", "alert.view"));
        });

        // The signing key is required. Falling back to a literal baked into the source would mean a
        // misconfigured environment silently signs and validates tokens with a publicly known key,
        // letting anyone forge a token for any user - so fail fast at startup instead.
        var jwtKey = config["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(jwtKey))
        {
            throw new InvalidOperationException(
                "Jwt:Key is not configured. Set it via user-secrets (dotnet user-secrets set \"Jwt:Key\" \"<key>\") " +
                "or the Jwt__Key environment variable.");
        }

        if (Encoding.UTF8.GetByteCount(jwtKey) < 32)
        {
            throw new InvalidOperationException("Jwt:Key must be at least 32 bytes to sign HMAC-SHA256 tokens.");
        }

        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = config["Jwt:Issuer"],
                ValidAudience = config["Jwt:Audience"],
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                ClockSkew = TimeSpan.Zero
            };

            options.Events = new JwtBearerEvents
            {
                OnChallenge = context =>
                {
                    context.HandleResponse();
                    context.Response.StatusCode = 401;
                    context.Response.ContentType = "application/json";
                    return Task.CompletedTask;
                }
            };
        });

        return services;
    }

    /// <summary>
    /// A global per-user (else per-IP) limit on every endpoint, plus stricter per-IP policies for the
    /// unauthenticated auth endpoints, which are what a password- or code-guessing attack goes through.
    /// </summary>
    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // A body the UI can show (the apps display `message`), and Retry-After so clients can back off.
            options.OnRejected = async (context, ct) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);

                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { message = "Too many attempts. Please wait a few minutes and try again." }, ct);
            };

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var partitionKey =
                    context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                    ?? context.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown";

                return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 300,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
            });

            // Login, Google login, register, reset, refresh, logout, change-password.
            options.AddPolicy(RateLimitPolicies.Auth, context =>
                RateLimitPartition.GetFixedWindowLimiter(ClientIp(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));

            // Each request sends an email through Brevo (paid, and abusable to flood someone's inbox).
            options.AddPolicy(RateLimitPolicies.Otp, context =>
                RateLimitPartition.GetFixedWindowLimiter(ClientIp(context), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 5,
                    Window = TimeSpan.FromMinutes(15),
                    QueueLimit = 0
                }));
        });

        return services;
    }

    private static string ClientIp(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
