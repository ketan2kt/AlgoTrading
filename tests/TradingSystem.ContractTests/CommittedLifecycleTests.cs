using TradingSystem.Infrastructure.Execution;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Broker.Upstox;

namespace TradingSystem.ContractTests;

public sealed class CommittedLifecycleTests
{
    [Fact]
    public async Task DelayedPriceCannotHoldUpKnownFillButDoesNotMaskBadIdentityOrCancellation()
    {
        var stalled = new TaskCompletionSource<(decimal?, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pending = default;
        var result = await ExecutionFillPrice.ReadAsync(token =>
        {
            pending = token;
            return stalled.Task;
        }, default).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Null(result.Average);
        Assert.Equal(0, result.Quantity);
        Assert.True(pending.IsCancellationRequested);
        stalled.SetCanceled();
        Assert.Null((await ExecutionFillPrice.ReadAsync(_ => throw new GrowwApiException("timeout", statusCode: 504), default)).Average);
        Assert.Null((await ExecutionFillPrice.ReadAsync(_ => throw new UpstoxExecutionException(503), default)).Average);
        Assert.Equal(101m, (await ExecutionFillPrice.ReadAsync(_ => Task.FromResult<(decimal?, int)>((101m, 20)), default)).Average);
        await Assert.ThrowsAsync<UpstoxExecutionException>(() =>
            ExecutionFillPrice.ReadAsync(_ => throw new UpstoxExecutionException(401), default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExecutionFillPrice.ReadAsync(_ => throw new InvalidDataException(), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExecutionFillPrice.ReadAsync(ct => Task.FromCanceled<(decimal?, int)>(ct), new CancellationToken(true)));
    }

    [Theory]
    [InlineData("Groww", "Upstox")]
    [InlineData("Upstox", "Groww")]
    public async Task BrokerNotificationsAreIndependentAndCoalesced(string first, string second)
    {
        using var wake = new LiveExecutionWakeSignal();
        Task<bool> Drain(string broker) => wake.WaitAsync(TimeSpan.Zero, CancellationToken.None, broker);
        wake.Notify();
        wake.Notify();
        Assert.True(await Drain(first));
        Assert.False(await Drain(first));
        Assert.True(await Drain(second));
        Assert.False(await Drain(second));
        wake.NotifyGroww();
        Assert.False(await Drain("Upstox"));
        Assert.True(await Drain("Groww"));
        var one = wake.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None, first);
        var two = wake.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None, second);
        wake.Notify();
        Assert.True(await one);
        Assert.True(await two);
    }

    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(false, 59, 1)]
    [InlineData(false, 60, 0)]
    [InlineData(false, -1, 0)]
    [InlineData(true, 5, 0)]
    public async Task FailedReadReleasesOnlyAnUndecidedCurrentMinuteOnce(bool durable, int age, int expected)
    {
        var close = DateTimeOffset.UtcNow;
        var retry = new CandleClaimRecovery();
        var released = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var handoff = new EntryFeedRecheck<object>(TimeProvider.System);
            await Assert.ThrowsAsync<IOException>(() => handoff.RunAsync(() =>
            {
                handoff.Claim(() =>
                {
                    if (retry.TryRelease(close, close.AddSeconds(age))) released++;
                });
                if (durable) handoff.Decided();
                throw new IOException("Failed persistence");
            }));
        }
        Assert.Equal(expected, released);
        Assert.True(retry.TryRelease(close.AddMinutes(1), close.AddMinutes(1)));
        Assert.False(retry.TryRelease(close, close));
    }
}
