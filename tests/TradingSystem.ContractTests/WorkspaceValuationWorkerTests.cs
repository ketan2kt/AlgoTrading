using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.MarketData;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class WorkspaceValuationWorkerTests
{
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public async Task HttpSnapshotAdvancesWhilePublicationIsStillBlocked(string market)
    {
        var clock = new Clock();
        var probe = new BlockedPublisher(clock, market);
        using var services = new ServiceCollection().AddSingleton<IWorkspaceValuationReader>(probe)
            .AddSingleton<ILiveMarketDataPublisher>(probe).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new WorkspaceValuationSnapshots(scopes, clock);
        using var worker = new WorkspaceValuationWorker(scopes, clock, Options.Create(new LiveNiftyOptions { Enabled = true }),
            NullLogger<WorkspaceValuationWorker>.Instance, snapshots);
        await worker.StartAsync(default);
        try
        {
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var first = await snapshots.GetAsync(market, default);
            await probe.NextRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while ((await snapshots.GetAsync(market, deadline.Token)).ReadAtUtc == first.ReadAtUtc)
                await Task.Delay(10, deadline.Token);
            Assert.False(probe.Finished.Task.IsCompleted);
            probe.Release.SetResult();
            await probe.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await worker.StopAsync(default); }
    }

    private sealed class BlockedPublisher(Clock clock, string target) : ILiveMarketDataPublisher, IWorkspaceValuationReader
    {
        private int version;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Recovered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkspaceValuationSnapshot> GetAsync(string market, CancellationToken token)
        {
            var now = clock.GetUtcNow();
            var sequence = market == target ? Interlocked.Increment(ref version) : 0;
            if (sequence > 1) NextRead.TrySetResult();
            return Task.FromResult(new WorkspaceValuationSnapshot(market, now.AddMilliseconds(sequence - 100), now, []));
        }
        public async Task PublishValuationAsync(WorkspaceValuationSnapshot value, CancellationToken token)
        {
            if (value.Market != target) return;
            if (!Started.TrySetResult()) { Recovered.TrySetResult(); return; }
            try { await Release.Task.WaitAsync(token); }
            finally { Finished.SetResult(); }
        }
        public Task PublishAsync(string market, TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No chart requests.");
        public Task PublishNiftyAsync(TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken) =>
            PublishAsync("nifty", snapshot, cancellationToken);
    }

    [Fact]
    public async Task SlowMarketRecoversWithoutBlockingOtherMarketsOrCallingTheFullChartReader()
    {
        var clock=new Clock();var reader=new Reader(clock);var publisher=new Publisher();
        using var services=new ServiceCollection().AddSingleton<IWorkspaceValuationReader>(reader)
            .AddSingleton<ILiveMarketDataPublisher>(publisher).BuildServiceProvider();
        using var worker=new WorkspaceValuationWorker(services.GetRequiredService<IServiceScopeFactory>(),clock,
            Options.Create(new LiveNiftyOptions{Enabled=true}),NullLogger<WorkspaceValuationWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            await publisher.Arrived["nifty"].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(publisher.Arrived["sensex"].Task.IsCompleted);
            await publisher.Arrived["sensex"].Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(0,publisher.FullChartCalls);
            Assert.True(reader.SensexAttempts>=2);
        }
        finally { await worker.StopAsync(default); }
    }
    private sealed class Clock:TimeProvider
    { public override DateTimeOffset GetUtcNow()=>new(2026,12,4,6,0,0,TimeSpan.Zero); }
    private sealed class Reader(Clock clock):IWorkspaceValuationReader
    {
        public int SensexAttempts;
        public async Task<WorkspaceValuationSnapshot> GetAsync(string market,CancellationToken token)
        {
            if(market=="sensex" && Interlocked.Increment(ref SensexAttempts)==1)
                await Task.Delay(Timeout.Infinite,token);
            return new(market,clock.GetUtcNow(),clock.GetUtcNow(),[]);
        }
    }
    private sealed class Publisher:ILiveMarketDataPublisher
    {
        public int FullChartCalls;
        public readonly ConcurrentDictionary<string,TaskCompletionSource> Arrived=new(
            new[]{"nifty","sensex"}.Select(m=>new KeyValuePair<string,TaskCompletionSource>(m,new(TaskCreationOptions.RunContinuationsAsynchronously))));
        public Task PublishValuationAsync(WorkspaceValuationSnapshot value,CancellationToken token)
        { Arrived[value.Market].TrySetResult();return Task.CompletedTask; }
        public Task PublishAsync(string market,TradingWorkspaceSnapshot snapshot,CancellationToken token)
        { Interlocked.Increment(ref FullChartCalls);throw new InvalidOperationException("Display valuation cannot build a full chart."); }
        public Task PublishNiftyAsync(TradingWorkspaceSnapshot snapshot,CancellationToken token)=>PublishAsync("nifty",snapshot,token);
    }
}
