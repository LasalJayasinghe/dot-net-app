using dotnetApp.Infrastructure.Data;
using dotnetApp.Infrastructure.Data.Seeders;
using dotnetApp.Infrastructure.Startup;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    // The file sink writes inside the container, where nothing collects it - stdout is the only
    // place a hosted environment (Render/Docker) actually picks logs up from.
    .WriteTo.Console()
    .WriteTo.File("Logs/log-.txt", rollingInterval: RollingInterval.Day)
    .CreateLogger();


// Configuration lives in .env, not appsettings.json, so that secrets stay out of the repo and
// each environment (dev laptop, Contabo host, container) supplies its own values. Loaded before
// CreateBuilder so the values are already in the process environment when the default
// EnvironmentVariables provider reads them - that provider maps "__" to ":", so Jwt__Key in the
// file arrives as Jwt:Key in IConfiguration and overrides anything left in appsettings.json.
// onlyExactPath:false walks up parent directories, so running from bin/ still finds the file.
DotNetEnv.Env.Load(options: new DotNetEnv.LoadOptions(
    setEnvVars: true,
    // A real environment variable (systemd unit, docker -e, CI secret) must beat the file,
    // so the same image can be pointed at staging or production without editing .env.
    clobberExistingVars: false,
    onlyExactPath: false));

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// Required for ExcelDataReader
System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

// ── Services (grouped in Infrastructure/Startup/ServiceCollectionExtensions.cs) ─────────────────
var databaseAvailable = builder.Services.AddDatabase(config, builder.Environment);

builder.Host.UseSerilog();
builder.Services.AddMemoryCache();
builder.Services.AddControllers();
// SignalR — required for real-time Crypto Dashboard push
builder.Services.AddSignalR();

builder.Services
    .AddMarketData()
    .AddPortfolios()
    .AddNotifications(config)
    .AddTradingEngine()
    .AddAiAndNews(config)
    .AddBackgroundJobs()
    .AddIdentityAndJwt(config)
    .AddApiRateLimiting();

// ── CORS ─────────────────────────────────────────────────────────────────────────────────────
const string CorsPolicyName = "FrontendOrigins";

// Reflecting any origin while also allowing credentials defeats the browser rule that forbids
// "*" together with credentials: it lets any site on the internet make credentialed
// cross-origin calls to this API. Origins are allowlisted from configuration instead.
var allowedOrigins = (config
        .GetSection("Cors:AllowedOrigins")
        .Get<string[]>() ?? Array.Empty<string>())
    .Where(origin => !string.IsNullOrWhiteSpace(origin))
    .Select(origin => origin.Trim().TrimEnd('/'))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

if (allowedOrigins.Length == 0)
{
    throw new InvalidOperationException(
        "Cors:AllowedOrigins is not configured. List the exact front-end origins allowed to call " +
        "this API, e.g. \"Cors\": { \"AllowedOrigins\": [ \"http://localhost:3000\" ] }.");
}

builder.Services.AddCors(options =>
{
    options.AddPolicy(CorsPolicyName, policy =>
    {
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials() // required for SignalR cross-origin
            // Lets browsers reuse a preflight for 10 minutes instead of sending an OPTIONS request
            // before nearly every API call (the default cache is 5 seconds in Chromium).
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
    });
});

// Behind Cloudflare Tunnel every request reaches Kestrel from the cloudflared container, so without
// this the rate limiter would lump all anonymous callers into one shared bucket and logs would show a
// single IP. CF-Connecting-IP is set by Cloudflare's edge and overwrites anything the client sends.
// Only enable this when the API has no published port - if it were reachable directly, any caller
// could send the header and pick their own rate-limit partition.
var behindCloudflare = config.GetValue<bool>("ReverseProxy:Cloudflare");
if (behindCloudflare)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardedForHeaderName = "CF-Connecting-IP";
        // cloudflared's address on the Docker network is not fixed, so trust comes from the network
        // layout (nothing but cloudflared can reach the API) rather than an IP allowlist.
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
    });
}

var app = builder.Build();


// First in the pipeline so logging, HSTS, HTTPS redirection and rate limiting all see the real
// client IP and the original https scheme.
if (behindCloudflare)
{
    app.UseForwardedHeaders();
}

// The API only ever returns JSON (and the SignalR / MCP streams), so browsers are told never to sniff,
// frame or render its responses as a page, and not to leak the URL onward.
var isDevelopment = app.Environment.IsDevelopment();
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    // Skipped in Development, where the developer exception page needs its inline styles and scripts.
    if (!isDevelopment)
        headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    await next();
});

if (!isDevelopment)
{
    app.UseExceptionHandler("/error");
    app.UseHsts();
}

if (databaseAvailable)
{
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        try
        {
            if (db.Database.CanConnect())
            {
                Console.WriteLine("✅ Database connection SUCCESS");
            }
            else
            {
                Console.WriteLine("❌ Database connection FAILED");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("❌ Database ERROR: " + ex.Message);
        }

        // Apply pending EF migrations before anything touches the schema (the role seeder below, the
        // background jobs). Deploys therefore migrate themselves. Off in Development so a local run never
        // alters a database you didn't ask it to; force either way with Database:AutoMigrate.
        // A failed migration stops startup on purpose: running on a half-migrated schema is worse.
        if (app.Configuration.GetValue("Database:AutoMigrate", !isDevelopment))
        {
            var startupLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Migrations");
            var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
            if (pending.Count > 0)
            {
                startupLogger.LogInformation("Applying {Count} pending migration(s): {Names}", pending.Count, string.Join(", ", pending));
                await db.Database.MigrateAsync();
                startupLogger.LogInformation("Migrations applied.");
            }
        }

        await RoleSeeder.SeedRolesAndPermissionsAsync(scope.ServiceProvider);
    }
}

app.UseSerilogRequestLogging();

app.UseHttpsRedirection();
app.UseRouting();
app.UseCors(CorsPolicyName);
app.UseAuthentication();
// Runs after authentication so limits can be partitioned per user, but before authorization so
// that unauthenticated floods are throttled too rather than short-circuiting on a 401.
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();
app.Map("/error", (HttpContext http) =>
{
    // UseExceptionHandler re-executes into here; without pulling the exception off the feature
    // the original stack trace is lost and the caller just sees a bare 500.
    var handlerFeature = http.Features.Get<IExceptionHandlerFeature>();
    var pathFeature = http.Features.Get<IExceptionHandlerPathFeature>();

    if (handlerFeature?.Error is { } error)
    {
        Log.Error(
            error,
            "Unhandled exception on {Method} {Path}",
            pathFeature?.Endpoint?.DisplayName ?? http.Request.Method,
            pathFeature?.Path ?? http.Request.Path.Value);
    }
    else
    {
        Log.Error("Request failed on {Path} but no exception was captured", http.Request.Path.Value);
    }

    return Results.Problem();
});

// SignalR hub endpoint for the Crypto Trading Dashboard
app.MapHub<CryptoHub>("/hubs/crypto");

app.MapHealthChecks("/health");


app.Run();
