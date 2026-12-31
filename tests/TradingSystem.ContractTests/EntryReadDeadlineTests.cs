using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.ContractTests;

[Collection(nameof(FeedDeadlineTestsGroup))]
public sealed class EntryReadDeadlineTests
{
    private sealed class Lifetime : IAsyncDisposable
    {
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("Nifty instrument and controls")]
    [InlineData("Nifty cash and futures candles")]
    [InlineData("Sensex prior entries")]
    [InlineData("Sensex reference closes")]
    public async Task UncooperativeReadCannotDelayNextFreshDecisionOrReturnLate(string stage)
    {
        await using var services = new ServiceCollection().AddScoped<Lifetime>().BuildServiceProvider();
        // Exercise the production deadline. A shorter synthetic budget can cancel
        // the queued callback before it starts, never testing a stalled read.
        var gate = new EntryReadDeadline(services.GetRequiredService<IServiceScopeFactory>());
        var blocked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<Lifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.FromScopeAsync(stage, async (sp, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            started.SetResult(sp.GetRequiredService<Lifetime>());
            return await blocked.Task;
        }, default);
        try
        {
            var original = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var error = await Assert.ThrowsAsync<EntryReadDeadline.Unavailable>(
                () => first.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Contains(stage, error.Message);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(original.Disposed.Task.IsCompleted);
            var next = await gate.FromScopeAsync(stage, (sp, _) =>
            {
                Assert.NotSame(original, sp.GetRequiredService<Lifetime>());
                return Task.FromResult(2);
            }, default);
            Assert.Equal(2, next);
            blocked.TrySetResult(1);
            await original.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(first.IsFaulted);
        }
        finally { blocked.TrySetResult(1); }
    }

    [Fact]
    public async Task StalledLanesAreBoundedIndependentAndDrainLateFailures()
    {
        await using var services = new ServiceCollection().AddScoped<Lifetime>().BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var nifty = new EntryReadDeadline(scopes);
        var sensex = new EntryReadDeadline(scopes);
        var blocked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var first = new TaskCompletionSource<Lifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<Lifetime>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> Load(TaskCompletionSource<Lifetime> started) =>
            nifty.FromScopeAsync("Nifty input", (sp, _) =>
            {
                started.SetResult(sp.GetRequiredService<Lifetime>());
                return blocked.Task;
            }, stop.Token);
        try
        {
            var a = Load(first);
            var b = Load(second);
            var held = await Task.WhenAll(first.Task, second.Task).WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<EntryReadDeadline.Unavailable>(() =>
                nifty.FromScopeAsync<int>("Nifty input", (_, _) => throw new InvalidOperationException(), default));
            Assert.Equal(42, await sensex.FromScopeAsync("Sensex input", (_, _) => Task.FromResult(42), default));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
            blocked.TrySetException(new InvalidOperationException("late transport failure"));
            await Task.WhenAll(held.Select(x => x.Disposed.Task)).WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { blocked.TrySetResult(1); }
    }
}
