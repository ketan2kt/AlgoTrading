using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// Entry inputs only. A database connect or cancellation can outlive CancelAfter.
// The isolated scope stays with its read, never with the serial decision lane.
// Never wrap a write, order, strategy call, or a read using the caller's context.
internal sealed class EntryReadDeadline(IServiceScopeFactory scopes, TimeSpan? limit = null)
{
    private readonly TimeSpan budget = limit ?? TimeSpan.FromSeconds(2);
    private int outstanding;

    internal sealed class Unavailable(string stage) : TimeoutException(
        $"Fresh {stage} unavailable within the entry read budget.") { }

    internal Task<T> ReadAsync<T>(string stage, Func<TradingDbContext, CancellationToken, Task<T>> read,
        CancellationToken token) => FromScopeAsync(stage,
            (sp, ct) => read(sp.GetRequiredService<TradingDbContext>(), ct), token);

    internal async Task<T> FromScopeAsync<T>(string stage,
        Func<IServiceProvider, CancellationToken, Task<T>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Permit one fresh attempt while a previous read drains. Never queue
        // unbounded database work or let a blocked market consume the other lane.
        if (Interlocked.Increment(ref outstanding) > 2)
        {
            Interlocked.Decrement(ref outstanding);
            throw new Unavailable(stage);
        }
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var began = Stopwatch.GetTimestamp();
        var pending = Task.Run(async () =>
        {
            cancel.Token.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            return await read(scope.ServiceProvider, cancel.Token);
        });
        try
        {
            var result = await pending.WaitAsync(budget, token);
            token.ThrowIfCancellationRequested();
            // A delayed timer callback must not admit a late response.
            if (Stopwatch.GetElapsedTime(began) >= budget) throw new Unavailable(stage);
            return result;
        }
        catch (TimeoutException) when (!pending.IsCompleted || Stopwatch.GetElapsedTime(began) >= budget)
        {
            throw new Unavailable(stage);
        }
        finally
        {
            if (pending.IsCompleted)
            {
                if (pending.IsFaulted) _ = pending.Exception;
                cancel.Dispose();
                Interlocked.Decrement(ref outstanding);
            }
            else _ = DrainAsync(pending, cancel);
        }
    }

    private async Task DrainAsync(Task pending, CancellationTokenSource cancel)
    {
        try
        {
            try { await cancel.CancelAsync(); }
            catch (AggregateException) { /* The timed-out read has already failed closed. */ }
            try { await pending; }
            catch (Exception) { /* Observe late failure; never reuse or commit the result. */ }
        }
        finally
        {
            cancel.Dispose();
            Interlocked.Decrement(ref outstanding);
        }
    }
}
