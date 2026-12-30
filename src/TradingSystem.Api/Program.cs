using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Serilog;
using TradingSystem.Api;
using TradingSystem.Api.Hubs;
using TradingSystem.Api.Controllers;
using TradingSystem.Infrastructure;
using TradingSystem.Api.PublicContact;

// On small App Service plans, simultaneous cold EF, model and feed work
// otherwise queues both minute clocks behind worker injection. Keep any
// higher host minimum and leave I/O threads and maximum limits unchanged.
ThreadPool.GetMinThreads(out var workerMinimum, out var ioMinimum);
if (workerMinimum < 6) ThreadPool.SetMinThreads(6, ioMinimum);

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, logger) => logger
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext());

builder.Services.AddControllersWithViews().AddJsonOptions(options =>
    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi();
builder.Services.AddSignalR();
builder.Services
    .AddHealthChecks()
    .AddCheck<TradingSystem.Infrastructure.Persistence.TradingDatabaseHealthCheck>(
        "postgresql",
        tags: ["ready", "trading-ready"]);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(builder.Configuration.GetSection("PublicContact").Get<PublicContactOptions>() ?? new());
builder.Services.AddHttpClient<RecaptchaVerifier>(client => client.Timeout = TimeSpan.FromSeconds(8));
builder.Services.AddHostedService<ContactEmailWorker>();
builder.Services.AddOptions<ReadOnlyDiagnosticsOptions>()
    .Bind(builder.Configuration.GetSection(ReadOnlyDiagnosticsOptions.SectionName));
var dataProtectionPath = builder.Configuration["DataProtection:KeysPath"];
var keyDirectory = string.IsNullOrWhiteSpace(dataProtectionPath)
    ? Path.Combine(builder.Environment.ContentRootPath, ".data-protection-keys")
    : Path.GetFullPath(dataProtectionPath);
var dataProtection = builder.Services
    .AddDataProtection()
    .SetApplicationName("TradingSystem")
    .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
if (ReplayRecorderHosting.IsRecorder(builder.Configuration))
    throw new InvalidOperationException("Retired host role cannot start a trading website.");
if (OperatingSystem.IsWindows())
{
    dataProtection.ProtectKeysWithDpapi();
}
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = "__Host-TradingSystem-Antiforgery";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});
builder.Services.AddTradingSystemInfrastructure(builder.Configuration);
builder.Services.AddSingleton<SignalRLiveMarketDataPublisher>();
builder.Services.AddSingleton<TradingSystem.Application.MarketData.ILiveMarketDataPublisher>(
    services => services.GetRequiredService<SignalRLiveMarketDataPublisher>());
builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "__Host-TradingSystem";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromDays(1);
    options.SlidingExpiration = false;
    options.Events.OnSigningIn = TradingSystem.Api.Security.TradingDaySession.Apply;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});
builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter("authentication", limiter =>
    {
        limiter.PermitLimit = 5;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("diagnostics", limiter =>
    {
        limiter.PermitLimit = 12;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    // Isolate the desk's single ten-second snapshot from expensive diagnostics.
    options.AddSlidingWindowLimiter("swing-ledger", limiter =>
    {
        limiter.PermitLimit = 24;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.SegmentsPerWindow = 6;
        limiter.QueueLimit = 0;
    });
    options.AddPolicy("public-contact", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 3,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0
            }));
});
builder.Services
    .AddHttpClient("resilient-external")
    .AddStandardResilienceHandler();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseExceptionHandler();
app.UseSerilogRequestLogging();
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                       ForwardedHeaders.XForwardedProto
});
app.UseHttpsRedirection();
// A cached entry document can boot a retired dashboard after a release.
// Keep content-hashed JS/CSS cacheable; cover both direct and SPA routes.
var deskFiles = new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        if (string.Equals(context.File.Name, "index.html", StringComparison.OrdinalIgnoreCase))
            context.Context.Response.Headers.CacheControl = "no-store";
    }
};
app.UseDefaultFiles();
app.UseStaticFiles(deskFiles);
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHealthChecks("/health/live", new()
{
    Predicate = _ => false
}).AllowAnonymous();
var readiness = new DeploymentReadiness(app.Services);
app.MapHealthChecks("/health/ready", new()
{
    Predicate = registration => registration.Tags.Contains("ready"),
    ResponseWriter = readiness.WriteAsync
}).AllowAnonymous();
app.MapHub<SystemHealthHub>("/hubs/system-health");
app.MapFallbackToFile("index.html", deskFiles);

app.Run();

public partial class Program;
