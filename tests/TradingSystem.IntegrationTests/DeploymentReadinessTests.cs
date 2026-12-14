using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace TradingSystem.IntegrationTests;

public sealed class DeploymentReadinessTests
{
    private sealed class DatabaseProbe(HealthCheckResult result) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default) => Task.FromResult(result);
    }

    private static WebApplicationFactory<Program> Host(bool migrate, HealthCheckResult result) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:TradingDatabase", "Host=localhost;Database=test;Username=test");
            builder.UseSetting("DatabaseInitialization:ApplyMigrations", migrate.ToString());
            builder.ConfigureTestServices(services =>
            {
                foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                    (s.ImplementationFactory is not null ||
                     s.ImplementationType?.Namespace?.StartsWith("TradingSystem.", StringComparison.Ordinal) == true)).ToArray())
                    services.Remove(worker);
                services.PostConfigure<HealthCheckServiceOptions>(options =>
                {
                    options.Registrations.Clear();
                    options.Registrations.Add(new HealthCheckRegistration("postgresql",
                        new DatabaseProbe(result), HealthStatus.Unhealthy, ["ready"]));
                });
            });
        });

    private static HttpClient Connect(WebApplicationFactory<Program> host) => host.CreateClient(
        new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    [Fact]
    public async Task ProcessIdentityIsStableUntilReplacementEvenOnSameBuild()
    {
        await using var previous = Host(true, HealthCheckResult.Healthy());
        await using var current = Host(false, HealthCheckResult.Healthy());
        using var a = Connect(previous);
        using var b = Connect(current);
        using var old = await a.GetAsync("/health/ready");
        using var first = await b.GetAsync("/health/ready");
        using var second = await b.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("Healthy", await first.Content.ReadAsStringAsync());
        Assert.Equal("migrating", old.Headers.GetValues("X-Release-Mode").Single());
        Assert.Equal("normal", first.Headers.GetValues("X-Release-Mode").Single());
        Assert.Equal(old.Headers.GetValues("X-Release-Build"), first.Headers.GetValues("X-Release-Build"));
        var boot = first.Headers.GetValues("X-Release-Boot").Single();
        Assert.NotEqual(old.Headers.GetValues("X-Release-Boot").Single(), boot);
        Assert.Equal(boot, second.Headers.GetValues("X-Release-Boot").Single());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyPendingSchemaProducesAMigrationSignal(bool pending)
    {
        var result = pending
            ? HealthCheckResult.Unhealthy("private", data: new Dictionary<string, object> { ["pendingMigrationCount"] = 1 })
            : HealthCheckResult.Unhealthy("private", new TimeoutException("private"));
        await using var host = Host(false, result);
        using var client = Connect(host);
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync());
        Assert.Equal(pending, response.Headers.Contains("X-Release-Schema"));
        Assert.DoesNotContain("private", response.Headers.ToString(), StringComparison.Ordinal);
    }
}
