using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.MarketData;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class WorkspaceValuationWorkerTests
{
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
            await publisher.Arrived["sensex"].Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(publisher.Arrived["bank-nifty"].Task.IsCompleted);
            await publisher.Arrived["bank-nifty"].Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(0,publisher.FullChartCalls);
            Assert.True(reader.BankAttempts>=2);
        }
        finally { await worker.StopAsync(default); }
    }
    private sealed class Clock:TimeProvider
    { public override DateTimeOffset GetUtcNow()=>new(2026,12,4,6,0,0,TimeSpan.Zero); }
    private sealed class Reader(Clock clock):IWorkspaceValuationReader
    {
        public int BankAttempts;
        public async Task<WorkspaceValuationSnapshot> GetAsync(string market,CancellationToken token)
        {
            if(market=="bank-nifty" && Interlocked.Increment(ref BankAttempts)==1)
                await Task.Delay(Timeout.Infinite,token);
            return new(market,clock.GetUtcNow(),clock.GetUtcNow(),[]);
        }
    }
    private sealed class Publisher:ILiveMarketDataPublisher
    {
        public int FullChartCalls;
        public readonly ConcurrentDictionary<string,TaskCompletionSource> Arrived=new(
            new[]{"nifty","sensex","bank-nifty"}.Select(m=>new KeyValuePair<string,TaskCompletionSource>(m,new(TaskCreationOptions.RunContinuationsAsynchronously))));
        public Task PublishValuationAsync(WorkspaceValuationSnapshot value,CancellationToken token)
        { Arrived[value.Market].TrySetResult();return Task.CompletedTask; }
        public Task PublishAsync(string market,TradingWorkspaceSnapshot snapshot,CancellationToken token)
        { Interlocked.Increment(ref FullChartCalls);throw new InvalidOperationException("Display valuation cannot build a full chart."); }
        public Task PublishNiftyAsync(TradingWorkspaceSnapshot snapshot,CancellationToken token)=>PublishAsync("nifty",snapshot,token);
    }
}
