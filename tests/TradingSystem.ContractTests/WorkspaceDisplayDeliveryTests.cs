using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

// Uses the real two-second HTTP cancellation deadline, including while the
// test is releasing ten concurrent readers. Keep the production deadline and
// the overlap; don't compete with unrelated suites for the runner's threads.
[Collection(nameof(FeedDeadlineTestsGroup))]
public sealed class WorkspaceDisplayDeliveryTests
{
    [Theory]
    [InlineData("NSE", "NIFTY", "nifty")]
    [InlineData("BSE", "SENSEX", "sensex")]
    public void BrokerIndexResponsesUseTheirOriginalClockNotAnInventedTradeTimestamp(string exchange, string symbol, string market)
    {
        var clock=new Clock();var cache=new WorkspaceIndexQuoteCache(clock);
        var quote=new GrowwQuote(100,null,null,null,null,null,null,null,null){Source="Upstox",ObservedAtUtc=clock.Now.AddMilliseconds(-100)};
        cache.Observe(new(exchange,"CASH",symbol),quote,clock.Now);
        Assert.Equal(quote.ObservedAtUtc,cache.Read(market)!.SourceAtUtc);
        Assert.Null(quote.LastTradeTimeEpochMilliseconds);
        cache.Observe(new(exchange,"FNO",symbol),quote with {LastPrice=200},clock.Now);
        Assert.Equal(100,cache.Read(market)!.Price);
        var missing=new WorkspaceIndexQuoteCache(clock);
        missing.Observe(new(exchange,"CASH",symbol),quote with {ObservedAtUtc=null},clock.Now);
        Assert.Null(missing.Read(market));
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 7, 5, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void IndexDeliveryRetainsSourceReceiptAndCannotRefreshAnOldOrInvalidQuote(string market)
    {
        var clock = new Clock(); var cache = new WorkspaceIndexQuoteCache(clock);
        cache.Observe(market, 100, "Groww", clock.Now.AddMilliseconds(-20), clock.Now);
        var original = cache.Read(market)!;
        Assert.Equal(clock.Now.AddMilliseconds(-20), original.SourceAtUtc);
        cache.Observe(market, 90, "Upstox", clock.Now.AddSeconds(-1), clock.Now);
        cache.Observe(market, 0, "Groww", clock.Now, clock.Now);
        cache.Observe(market, 200, "Groww", clock.Now.AddSeconds(1), clock.Now);
        cache.Observe(market, 200, "Groww", clock.Now, clock.Now.AddSeconds(1));
        Assert.Same(original, cache.Read(market));
        clock.Now = clock.Now.AddSeconds(40);
        Assert.Same(original, cache.Read(market)); // Reads never renew clocks.
        cache.Observe(market, 101, "Upstox", clock.Now, clock.Now);
        Assert.Equal(101, cache.Read(market)!.Price);
        Assert.Equal("Upstox", cache.Read(market)!.Provider);
    }

    [Fact]
    public async Task IndexPushHasNoDatabaseOrChartDependencyAndSlowMarketDoesNotBlockOthers()
    {
        var clock = new Clock(); var cache = new WorkspaceIndexQuoteCache(clock); var publisher = new Publisher();
        using var worker = new WorkspaceIndexQuoteWorker(cache, publisher, Options.Create(new LiveNiftyOptions { Enabled = true }),
            NullLogger<WorkspaceIndexQuoteWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            // Nifty transport stalls. Both queues are bounded/independent.
            cache.Observe("nifty", 100, "Groww", clock.Now, clock.Now);
            await publisher.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cache.Observe("sensex", 101, "Groww", clock.Now, clock.Now);
            cache.Observe("bank-nifty", 102, "Upstox", clock.Now, clock.Now);
            await publisher.Sensex.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(publisher.Bank.Task.IsCompleted);
            for (var i = 1; i <= 100; i++)
            {
                clock.Now = clock.Now.AddMilliseconds(1);
                cache.Observe("nifty", 100 + i, "Groww", clock.Now, clock.Now);
            }
            await publisher.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(200, publisher.Values.Last(q => q.Market == "nifty").Price);
            Assert.Equal(0, publisher.FullReads);
        }
        finally { await worker.StopAsync(default); }
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public async Task HttpFallbackSharesHealthyPulsesAndIndependentlyRefreshesASilentWorker(string market)
    {
        var clock = new Clock(); var reader = new Reader(clock);
        using var services = new ServiceCollection().AddSingleton<IWorkspaceValuationReader>(reader).BuildServiceProvider();
        var snapshots = new WorkspaceValuationSnapshots(services.GetRequiredService<IServiceScopeFactory>(), clock);
        var pending = Enumerable.Range(0, 10).Select(_ => snapshots.GetAsync(market, default)).ToArray();
        reader.Release.TrySetResult();
        var first = (await Task.WhenAll(pending))[0];
        Assert.Equal(1, reader.Calls);
        clock.Now = clock.Now.AddSeconds(1);
        Assert.Same(first, await snapshots.GetAsync(market, default));
        clock.Now = clock.Now.AddMilliseconds(300);
        var refreshed = await snapshots.GetAsync(market, default);
        Assert.Equal(clock.Now, refreshed.ObservedAtUtc);
        Assert.Equal(2, reader.Calls);
        clock.Now = clock.Now.AddSeconds(1);
        // Worker publishes a newer authoritative lifecycle; late HTTP cannot roll it back.
        var closed = first with { ReadAtUtc = clock.Now, ObservedAtUtc = clock.Now };
        snapshots.Store(closed); snapshots.Store(first);
        Assert.Same(closed, await snapshots.GetAsync(market, default));
        Assert.Equal(2, reader.Calls);
    }

    [Theory]
    [InlineData("nifty", "NSE")]
    [InlineData("sensex", "BSE")]
    public void ASlowReadCannotUndoANewerSubscriptionOrReactivateAClosedOption(string market, string exchange)
    {
        var now = new Clock().Now;
        var stream = new WorkspaceOptionStreamCache();
        var request = new GrowwQuoteRequest(exchange, "FNO", "TESTCE");
        var key = exchange + "_FO|1";
        stream.SetActive(market, [(key, request)], now);
        stream.SetActive(market, [], now.AddSeconds(-1));
        Assert.Equal(request, stream.Active()[key]);
        stream.SetActive(market, [], now.AddSeconds(1));
        stream.SetActive(market, [(key, request)], now);
        Assert.Empty(stream.Active());
    }

    [Theory]
    [InlineData("nifty", "sensex")]
    [InlineData("sensex", "nifty")]
    public async Task ConcurrentFallbackFailurePreservesClocksAndDoesNotHoldUpOtherMarket(string market, string other)
    {
        var clock = new Clock();
        var reader = new Reader(clock) { FailingMarket = market };
        using var services = new ServiceCollection().AddSingleton<IWorkspaceValuationReader>(reader).BuildServiceProvider();
        var snapshots = new WorkspaceValuationSnapshots(services.GetRequiredService<IServiceScopeFactory>(), clock);
        var old = new WorkspaceValuationSnapshot(market, clock.Now, clock.Now, []);
        snapshots.Store(old);
        clock.Now = clock.Now.AddSeconds(5);
        var pending = Enumerable.Range(0, 10).Select(_ => snapshots.GetAsync(market, default)).ToArray();
        Assert.Equal(other, (await snapshots.GetAsync(other, default)).Market);
        Assert.False(pending[0].IsCompleted);
        reader.Release.SetResult();
        Assert.All(await Task.WhenAll(pending), item => Assert.Same(old, item));
        Assert.Equal(2, reader.Calls);
        reader.FailingMarket = null;
        clock.Now = clock.Now.AddSeconds(1);
        var fresh = await snapshots.GetAsync(market, default);
        Assert.Equal(clock.Now, fresh.ObservedAtUtc);
        clock.Now = clock.Now.AddHours(7);
        Assert.Same(fresh, await snapshots.GetAsync(market, default));
        Assert.Equal(3, reader.Calls);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public async Task RecentEnvelopeWithOldHeldQuoteDoesNotSuppressIndependentRead(string market)
    {
        var clock = new Clock();
        var reader = new Reader(clock);
        reader.Release.SetResult();
        using var services = new ServiceCollection().AddSingleton<IWorkspaceValuationReader>(reader).BuildServiceProvider();
        var snapshots = new WorkspaceValuationSnapshots(services.GetRequiredService<IServiceScopeFactory>(), clock);
        var old = clock.Now.AddSeconds(-3);
        var position = new WorkspacePositionValuation(Guid.NewGuid(), old, null, 100, null,
            new("Fresh", "Groww", old, old, clock.Now), 1, 100);
        snapshots.Store(new(market, clock.Now.AddMilliseconds(-1), clock.Now, [position]));
        Assert.Empty((await snapshots.GetAsync(market, default)).Positions);
        Assert.Equal(1, reader.Calls);
        snapshots.Store(new(market, clock.Now.AddMilliseconds(1), clock.Now, [position]));
        await snapshots.GetAsync(market, default);
        Assert.Equal(1, reader.Calls);
        clock.Now = clock.Now.AddSeconds(1);
        await snapshots.GetAsync(market, default);
        Assert.Equal(2, reader.Calls);
    }

    private sealed class Reader(Clock clock) : IWorkspaceValuationReader
    {
        public int Calls;
        public string? FailingMarket;
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<WorkspaceValuationSnapshot> GetAsync(string market, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (FailingMarket == null || FailingMarket == market) await Release.Task.WaitAsync(token);
            if (FailingMarket == market) throw new TimeoutException("Simulated valuation outage.");
            return new(market, clock.Now, clock.Now, []);
        }
    }
    private sealed class Publisher : ILiveMarketDataPublisher
    {
        public int FullReads;
        private int nifty;
        public ConcurrentQueue<WorkspaceIndexQuote> Values = new();
        public TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Sensex = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Bank = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task PublishIndexQuoteAsync(WorkspaceIndexQuote value, CancellationToken token)
        {
            if (value.Market == "nifty" && Interlocked.Increment(ref nifty) == 1)
            { Blocked.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            Values.Enqueue(value);
            if (value.Market == "sensex") Sensex.TrySetResult();
            if (value.Market == "bank-nifty") Bank.TrySetResult();
            if (value.Market == "nifty") Recovered.TrySetResult();
        }
        public Task PublishAsync(string market, TradingWorkspaceSnapshot snapshot, CancellationToken token)
        { FullReads++; throw new InvalidOperationException("Must not build a full chart."); }
        public Task PublishNiftyAsync(TradingWorkspaceSnapshot snapshot, CancellationToken token) => PublishAsync("nifty", snapshot, token);
    }
}
