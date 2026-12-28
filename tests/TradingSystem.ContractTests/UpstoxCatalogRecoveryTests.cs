using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class UpstoxCatalogRecoveryTests
{
    [Fact]
    public async Task RestartReusesOnlyAnIntactCurrentDayCatalogAndFallsBackOnDamage()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var keys = new EphemeralDataProtectionProvider();
            var disk = new UpstoxSessionCatalog(root.FullName, keys);
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(330)).Date);
            var symbols = new[] { "NSE_INDEX|Nifty 50", "BSE_INDEX|SENSEX", "NSE_FO|12", "BSE_FO|34" };
            var rows = symbols.ToDictionary(k => k, k => JsonSerializer.SerializeToElement(new { instrument_key = k }));
            await disk.StoreAsync(today, rows, default);
            var restarted = new UpstoxSessionCatalog(root.FullName, keys);
            Assert.Equal(symbols.Order(), (await restarted.ReadAsync(today, default))!.Keys.Order());
            Assert.Null(await restarted.ReadAsync(today.AddDays(1), default));
            Assert.Null(await new UpstoxSessionCatalog(root.FullName, new EphemeralDataProtectionProvider())
                .ReadAsync(today, default));
            using var services = new ServiceCollection().BuildServiceProvider();
            using var factory = new CatalogHandler();
            factory.Release.SetResult();
            UpstoxPaperDataClient Start() => new(factory, new ConfigurationBuilder().Build(),
                services.GetRequiredService<IServiceScopeFactory>(), new UpstoxPaperQuoteCache(),
                TimeProvider.System, sessionCatalog: restarted);
            using (var cached = Start()) await cached.PrepareAsync(default);
            Assert.Equal(0, factory.Calls);
            var cache = Assert.Single(root.GetFiles("*.v1", SearchOption.AllDirectories));
            await File.WriteAllBytesAsync(cache.FullName, [1, 2, 3]);
            using (var cold = Start()) await cold.PrepareAsync(default);
            Assert.Equal(1, factory.Calls);
            Assert.Null(await restarted.ReadAsync(today, default));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void MissingStripDoesNotWaitThirtySecondsAfterRestart()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), SensexContinuationWarmup.RefreshInterval(0));
        Assert.Equal(TimeSpan.FromSeconds(30), SensexContinuationWarmup.RefreshInterval(22));
    }

    [Fact]
    public async Task TimedOutCallerDoesNotRestartCatalogForTheOtherMarkets()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var factory = new CatalogHandler();
        using var client = new UpstoxPaperDataClient(factory, new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>(), new UpstoxPaperQuoteCache(), TimeProvider.System);
        using var cancel = new CancellationTokenSource();
        var first = client.PrepareAsync(cancel.Token);
        await factory.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var bank = client.PrepareAsync(default);
        var sensex = client.PrepareAsync(default);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        factory.Release.SetResult();
        await Task.WhenAll(bank,sensex).WaitAsync(TimeSpan.FromSeconds(5));
        await client.PrepareAsync(default);
        Assert.Equal(1,factory.Calls);
    }

    [Fact]
    public async Task FailedCatalogDoesNotPoisonTheNextRead()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var factory = new CatalogHandler { FailFirst = true };
        using var client = new UpstoxPaperDataClient(factory, new ConfigurationBuilder().Build(),
            services.GetRequiredService<IServiceScopeFactory>(), new UpstoxPaperQuoteCache(), TimeProvider.System);
        factory.Release.SetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PrepareAsync(default));
        await client.PrepareAsync(default);
        Assert.Equal(2,factory.Calls);
    }

    private sealed class CatalogHandler : HttpMessageHandler, IHttpClientFactory
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailFirst { get; init; }
        public int Calls;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var n = Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (FailFirst && n == 1) return new(HttpStatusCode.ServiceUnavailable);
            using var buffer = new MemoryStream();
            using (var stream = new GZipStream(buffer, CompressionLevel.Fastest, true))
                stream.Write(Encoding.UTF8.GetBytes("""[{"instrument_type":"INDEX","instrument_key":"NSE_INDEX|Nifty 50"}]"""));
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(buffer.ToArray()) };
        }
    }
}
