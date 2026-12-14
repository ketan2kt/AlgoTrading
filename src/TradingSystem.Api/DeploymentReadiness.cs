using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TradingSystem.Application.SystemStatus;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Api;

// Bind the running build, startup mode and database probe to ONE response.
// Settings from the Azure control plane can change before the new host starts.
internal sealed class DeploymentReadiness(IServiceProvider services)
{
    private readonly string boot = Guid.NewGuid().ToString("N");
    private readonly bool applying = services.GetRequiredService<IOptions<DatabaseInitializationOptions>>()
        .Value.ApplyMigrations;

    internal Task WriteAsync(HttpContext context, HealthReport report)
    {
        var headers = context.Response.Headers;
        headers["X-Release-Boot"] = boot;
        headers["X-Release-Build"] = context.RequestServices.GetRequiredService<ISystemStatusReader>()
            .GetCurrent().BuildVersion;
        headers["X-Release-Mode"] = applying ? "migrating" : "normal";
        // Never expose exception details, settings or database identifiers.
        if (report.Status == HealthStatus.Unhealthy &&
            report.Entries.TryGetValue("postgresql", out var db) &&
            db.Status == HealthStatus.Unhealthy && db.Exception is null &&
            db.Data.TryGetValue("pendingMigrationCount", out var count) && count is int and > 0 &&
            report.Entries.All(e => e.Key == "postgresql" || e.Value.Status == HealthStatus.Healthy))
        {
            headers["X-Release-Schema"] = "pending";
        }

        return context.Response.WriteAsync(report.Status.ToString(), context.RequestAborted);
    }
}
