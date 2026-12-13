using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Api.Controllers;
using TradingSystem.Application.Research.Swing;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.IntegrationTests;

public sealed class SwingScannerBoardEndpointTests
{
    private sealed class Clock : TimeProvider
    { public override DateTimeOffset GetUtcNow() => new(2026, 11, 29, 6, 0, 0, TimeSpan.Zero); }
    private sealed class Provider : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<string> Calls = [];
        public bool Fail;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri); Calls.Add(uri);
            if (Fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            if (uri.Contains("complete.json.gz", StringComparison.Ordinal))
            {
                Assert.Null(request.Headers.Authorization);
                var expiry = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var catalog = new[] { new { underlying_symbol = "BANKNIFTY", instrument_type = "CE", segment = "NSE_FO",
                    instrument_key = "NSE_FO|123", strike_price = 1000, lot_size = 30, expiry } };
                using var bytes = new MemoryStream();
                using (var zip = new GZipStream(bytes, CompressionLevel.Fastest, true)) zip.Write(JsonSerializer.SerializeToUtf8Bytes(catalog));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes.ToArray()) });
            }
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Contains("/days/1/", uri);
            var day = new DateOnly(2026, 11, 27);
            var candles = uri.Contains("NSE_INDEX|Nifty Bank", StringComparison.Ordinal)
                ? Enumerable.Range(0, 26).Select(i => { var p = i == 25 ? 1002 : 1005; return new object[] {
                    day.AddDays(i - 25).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + "T00:00:00+05:30", p, i == 25 ? 1006 : 1040, 990, p, 10000, 1000 }; }).ToArray()
                : new[] { new object[] { "2026-11-27T00:00:00+05:30", 10, 11, 9, 10, 20000, 2000 } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { status = "success", data = new { candles } }), Encoding.UTF8, "application/json") });
        }
    }
    [Fact]
    public async Task ProviderDailyDataFlowsThroughExistingScannerToReadOnlyBoard()
    {
        using var provider = new Provider(); using var services = new ServiceCollection().BuildServiceProvider();
        using var client = new UpstoxPaperDataClient(provider, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ReplayBackup:UpstoxAnalyticsToken"] = "test-only-not-a-credential" }).Build(),
            services.GetRequiredService<IServiceScopeFactory>(), new UpstoxPaperQuoteCache(), new Clock());
        using var board = new SwingScannerBoardService(client, new Clock());
        var controller = new SwingScannerBoardController(board) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var response = Assert.IsType<OkObjectResult>((await controller.Read("BANKNIFTY", default)).Result);
        var result = Assert.IsType<SwingScannerBoard>(response.Value);
        Assert.Equal("PendingReview", result.Status); var row = Assert.Single(result.Rows);
        Assert.Equal("NSE_FO|123", row.Contract); Assert.Equal(10, row.EntryReference); Assert.Equal(7, row.IndicativeStop);
        Assert.Equal(20, row.IndicativeTarget); Assert.Equal(3, provider.Calls.Count);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl);
        Assert.Equal("Administrator", Assert.Single(typeof(SwingScannerBoardController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()).Roles);
        Assert.IsType<BadRequestObjectResult>((await controller.Read("OTHER", default)).Result);
    }
    [Fact]
    public async Task ProviderRateLimitReturnsSanitizedUnavailableAndDoesNotChangePaperBackoff()
    {
        using var provider = new Provider { Fail = true }; using var services = new ServiceCollection().BuildServiceProvider();
        using var client = new UpstoxPaperDataClient(provider, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ReplayBackup:UpstoxAnalyticsToken"] = "test-only" }).Build(),
            services.GetRequiredService<IServiceScopeFactory>(), new UpstoxPaperQuoteCache(), new Clock());
        using var board = new SwingScannerBoardService(client, new Clock());
        var controller = new SwingScannerBoardController(board) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var result = Assert.IsType<ObjectResult>((await controller.Read("BANKNIFTY", default)).Result);
        Assert.Equal(503, result.StatusCode);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        Assert.Equal(0L, typeof(UpstoxPaperDataClient).GetField("retryNotBeforeTicks", flags)!.GetValue(client));
        await controller.Read("BANKNIFTY", default); Assert.Single(provider.Calls);
    }
    [Fact]
    public void InvalidProviderDailyObservationsAreRejectedInsteadOfShownAsOpportunities()
    {
        using var invalid = JsonDocument.Parse("""{"status":"success","data":{"candles":[["2026-11-27T00:00:00+05:30",10,9,11,10,100,100]]}}""");
        Assert.Throws<ArgumentException>(() => UpstoxPaperDataClient.ParseSwingDays(invalid.RootElement));
    }
}
