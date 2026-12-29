using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.Broker.Upstox;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class ShadowExecutionTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 29, 5, 0, 0, TimeSpan.Zero);
    private static ShadowEntry Entry(string market = "NIFTY", string side = "CE") =>
        new(Guid.NewGuid(), market, "Intraday", market + "26DEC25000" + side, 300, 100m, At, At.AddMilliseconds(500));
    private static HistoricalQuoteObservation Quote(ShadowEntry e, string broker, int ms, decimal ask = 101m, int qty = 300) =>
        new(Guid.Empty, At.AddMilliseconds(ms), e.Contract,
            new(99m, At.AddMilliseconds(ms).ToUnixTimeMilliseconds(), 98m, 500, ask, qty, 100, 0, 0) { Source = broker });

    [Theory]
    [InlineData("NIFTY", "Groww", "CE", 1999, 101, 300)]
    [InlineData("SENSEX", "Groww", "PE", 2000, 99, -300)]
    [InlineData("NIFTY", "Upstox", "PE", 2010, 100, 0)]
    [InlineData("SENSEX", "Upstox", "CE", 900, 102, 600)]
    public async Task DecisionThroughBookIncludesQueueTimeAndSignedCost(string market, string broker,
        string side, int elapsed, int ask, int cost)
    {
        var e = Entry(market, side);
        var cache = new ProtectionQuoteCache();
        cache.Observe(Quote(e, broker, elapsed - 50, ask));
        using var services = new ServiceCollection().BuildServiceProvider();
        using var monitor = new ShadowExecutionMonitor(new(NullLogger<ShadowEntryQueue>.Instance),
            new ReadProbe(), cache, services.GetRequiredService<IServiceScopeFactory>(),
            new Clock(At.AddMilliseconds(elapsed)), NullLogger<ShadowExecutionMonitor>.Instance);
        var result = await monitor.MeasureAsync(e, broker, default);
        Assert.Equal(500, result.PaperMs);
        Assert.Equal(110, result.RouteMs);
        Assert.Equal(elapsed, result.ReadyMs);
        Assert.Equal(cost, result.EstimatedSlippage);
        var persisted = ShadowExecutionMonitor.Audit(e, [result]);
        Assert.Equal(result, Assert.Single(EfDailyTradingDiagnosticsReader.ReadShadow(["{}", persisted.AfterJson], [market])));
        Assert.Empty(EfDailyTradingDiagnosticsReader.ReadShadow([persisted.AfterJson], [market == "NIFTY" ? "SENSEX" : "NIFTY"]));
    }

    [Fact]
    public void NeverPricesMissingStaleFutureOrWrongDepthOrDisconnectedRoute()
    {
        var e = Entry();
        var good = Quote(e, "Groww", 1500);
        var ok = new ShadowRoute("OK", 100);
        foreach (var book in new HistoricalQuoteObservation?[] { null, Quote(e,"Upstox",1500),
            Quote(Entry(side:"PE"),"Groww",1500), Quote(e,"Groww",800), Quote(e,"Groww",2100),
            good with { DepthSourceAtUtc = At.AddSeconds(-2) },
            good with { BrokerObservedAtUtc = At.AddSeconds(3) },
            Quote(e,"Groww",1500,101,299), Quote(e,"Groww",1500,103), Quote(e,"Groww",1500,95) })
        {
            var row = ShadowExecutionMonitor.Evaluate(e,"Groww",ok,At.AddSeconds(2),book);
            Assert.NotEqual("OK",row.BookStatus);
            Assert.Null(row.ReadyMs);
            Assert.Null(row.EstimatedSlippage);
        }
        var failed = ShadowExecutionMonitor.Evaluate(e,"Groww",new("Not connected"),At.AddSeconds(2),good);
        Assert.Null(failed.ReadyMs);
        Assert.Null(failed.EstimatedSlippage);
    }

    [Fact]
    public async Task UnresponsiveReadCannotStopOtherBrokerOrBeCountedAsFast()
    {
        var e = Entry("SENSEX", "PE");
        var cache = new ProtectionQuoteCache();
        cache.Observe(Quote(e,"Groww",900));
        using var services = new ServiceCollection().BuildServiceProvider();
        using var monitor = new ShadowExecutionMonitor(new(NullLogger<ShadowEntryQueue>.Instance),
            new StalledProbe(), cache, services.GetRequiredService<IServiceScopeFactory>(),
            new Clock(At.AddSeconds(1)), NullLogger<ShadowExecutionMonitor>.Instance);
        var slow = monitor.MeasureAsync(e, "Upstox", default);
        var good = await monitor.MeasureAsync(e, "Groww", default);
        Assert.Equal(1000, good.ReadyMs);
        var missing = await slow.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal("Timed out",missing.RouteStatus);
        Assert.Null(missing.ReadyMs);
        Assert.Null(missing.EstimatedSlippage);
    }

    private sealed class StalledProbe : IShadowRouteProbe
    {
        public Task<ShadowRoute> ReadAsync(string broker, string market, CancellationToken token) =>
            broker == "Groww" ? Task.FromResult(new ShadowRoute("OK",100)) : new TaskCompletionSource<ShadowRoute>().Task;
    }

    [Fact]
    public void QueueOverflowCannotBlockWakeOrSendAnOrder()
    {
        var queue = new ShadowEntryQueue(NullLogger<ShadowEntryQueue>.Instance);
        using var wake = new LiveExecutionWakeSignal(queue);
        for (var i = 0; i < 80; i++) wake.Observe(Entry());
        wake.Notify();
        var count = 0;
        while(queue.Reader.TryRead(out _)) count++;
        Assert.Equal(64, count);
    }

    [Theory]
    [InlineData("NIFTY", "Groww")]
    [InlineData("SENSEX", "Groww")]
    [InlineData("NIFTY", "Upstox")]
    [InlineData("SENSEX", "Upstox")]
    public async Task ExecutionClientsAreGetOnlyUncachedAndBackOffOn429(string market,string broker)
    {
        var credentials = new Tokens();
        using var services = new ServiceCollection().AddSingleton<IGrowwTokenVault>(credentials)
            .AddSingleton<IUpstoxExecutionCredentialProvider>(credentials).BuildServiceProvider();
        using var handler = new Transport();
        var probe = new ShadowRouteProbe(handler, services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new UpstoxExecutionOptions { Enabled = true, StaticIpVerified = true }), new Clock(At));
        Assert.Equal("OK", (await probe.ReadAsync(broker, market, default)).Status);
        Assert.Equal("OK", (await probe.ReadAsync(broker, market, default)).Status);
        handler.Status = HttpStatusCode.TooManyRequests;
        Assert.Null((await probe.ReadAsync(broker, market, default)).Milliseconds);
        Assert.Equal("Rate limited", (await probe.ReadAsync(broker, market, default)).Status);
        Assert.Equal(3, handler.Reads);
        Assert.Equal(broker == "Groww" ? GrowwBrokerGateway.ApiClientName : UpstoxExecutionHttp.ClientName, handler.Name);
    }

    private sealed class Tokens : IGrowwTokenVault, IUpstoxExecutionCredentialProvider
    {
        public Task<GrowwTokenStatus> GetStatusAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> GetValidTokenAsync(CancellationToken cancellationToken) => Task.FromResult<string?>("fixture");
        public Task<GrowwTokenStatus> StoreAsync(string accessToken,string actor,CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<UpstoxExecutionAuthorization.Credential> ReadAsync(CancellationToken token) =>
            Task.FromResult(new UpstoxExecutionAuthorization.Credential("fixture","sample",["NFO","BFO"],false));
    }

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public int Reads;
        public string Name = "";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public HttpClient CreateClient(string name)
        {
            Name = name;
            return new HttpClient(this, false) { BaseAddress = new Uri("https://example.invalid/") };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Reads++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            var groww = Name == GrowwBrokerGateway.ApiClientName;
            Assert.Equal(groww ? "/v1/positions/user?segment=FNO" : "/v2/portfolio/short-term-positions",
                request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(groww
                ? """{"status":"SUCCESS","payload":{"positions":[]}}""" : """{"status":"success","data":[]}""") });
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    private sealed class ReadProbe : IShadowRouteProbe
    {
        public Task<ShadowRoute> ReadAsync(string broker,string market,CancellationToken token) =>
            Task.FromResult(new ShadowRoute("OK",110));
    }
}
