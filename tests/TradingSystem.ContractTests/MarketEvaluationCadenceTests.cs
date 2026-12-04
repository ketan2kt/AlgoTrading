using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.ContractTests;

public sealed class MarketEvaluationCadenceTests
{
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
