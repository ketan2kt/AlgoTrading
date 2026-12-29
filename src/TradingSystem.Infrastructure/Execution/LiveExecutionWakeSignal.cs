namespace TradingSystem.Infrastructure.Execution;

/// <summary>
/// Coalesces paper-entry notifications so the live mirror checks committed paper
/// sources promptly. The database remains authoritative; this is only a wake-up.
/// </summary>
internal sealed class LiveExecutionWakeSignal(ShadowEntryQueue? shadow = null) : IDisposable
{
    internal void Observe(ShadowEntry entry) => shadow?.Enqueue(entry);

    private readonly SemaphoreSlim groww = new(0, 1);
    private readonly SemaphoreSlim upstox = new(0, 1);

    public void Notify()
    {
        NotifyGroww();
        Release(upstox);
    }

    public void NotifyGroww() => Release(groww);

    private static void Release(SemaphoreSlim signal)
    {
        try { signal.Release(); }
        catch (SemaphoreFullException) { } // multiple paper legs share one wake-up
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken, string broker = "Groww") =>
        (broker == "Upstox" ? upstox : groww).WaitAsync(timeout, cancellationToken);

    public void Dispose()
    {
        groww.Dispose();
        upstox.Dispose();
    }
}
