using Microsoft.EntityFrameworkCore;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.ContractTests;

public sealed class MarketEvaluationCadenceTests
{
    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public void DisplayCountersAreOneProviderScopedSqlQuery(string source)
    {
        using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
            .UseNpgsql("Host=localhost;Database=offline_counts").Options,TimeProvider.System);
        var start = new DateTimeOffset(2026,12,14,3,45,0,TimeSpan.Zero);
        var sql = AutomatedPaperTradingService.ReadinessQuery(db,Guid.NewGuid(),source,
            start,start.AddMinutes(375),new DateOnly(2026,12,14),60).ToQueryString();
        Assert.Contains(source,sql);
        Assert.Contains("count(",sql,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EXISTS",sql);
    }

    [Fact]
    public void SkipOnlyRedundantProbesAndNeverDelayARetryOrTheNextClosedBar()
    {
        var open = new DateTimeOffset(2026, 12, 14, 13, 8, 0, TimeSpan.FromMinutes(330));
        Assert.False(MarketEvaluationCadence.AwaitNextClose(null,60,open.AddSeconds(80)));
        Assert.False(MarketEvaluationCadence.AwaitNextClose(open,60,open.AddSeconds(59)));
        Assert.True(MarketEvaluationCadence.AwaitNextClose(open,60,open.AddSeconds(60)));
        Assert.True(MarketEvaluationCadence.AwaitNextClose(open,60,open.AddSeconds(119)));
        Assert.False(MarketEvaluationCadence.AwaitNextClose(open,60,open.AddSeconds(120)));
        Assert.False(MarketEvaluationCadence.AwaitNextClose(open,60,open.AddMinutes(4)));
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public async Task SlowCycleNeverOverlapsOrQueuesCatchUpEvaluations(string market)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var running = 0;
        var maximum = 0;
        var lane = MarketEvaluationCadence.RunAsync(TimeProvider.System, TimeSpan.FromMilliseconds(10), async token =>
        {
            var active = Interlocked.Increment(ref running);
            maximum = Math.Max(maximum, active);
            try
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    first.SetResult();
                    await release.Task.WaitAsync(token);
                }
                else
                {
                    second.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
            }
            finally { Interlocked.Decrement(ref running); }
        }, stop.Token);
        try
        {
            await first.Task.WaitAsync(stop.Token);
            await Task.Delay(80, stop.Token);
            Assert.Equal(1, Volatile.Read(ref calls));
            release.SetResult();
            await second.Task.WaitAsync(stop.Token);
            await Task.Delay(50, stop.Token);
            Assert.Equal(2, Volatile.Read(ref calls));
            Assert.True(maximum == 1, market + " evaluation overlapped.");
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lane);
        }
    }
}
