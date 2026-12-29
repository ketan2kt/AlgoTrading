namespace TradingSystem.Infrastructure.Execution;

// One synchronous re-evaluation in the existing serial lane. Never schedule a
// second order, retry a broker submission or carry a retry into another minute.
internal sealed class EntryFeedRecheck<T>(TimeProvider clock) where T : class
{
    private DateTimeOffset close;
    private T? requested;
    private Action? undoClaim;
    internal T? Retry { get; private set; }
    internal bool Pending => requested != null && Retry == null;

    // Only rewind an in-memory claim, never a decision, durable signal or order.
    internal void Claim(Action release) => undoClaim = release;
    internal void Decided() => undoClaim = null;

    internal bool Request(DateTimeOffset minuteClose, T context)
    {
        if (Retry != null || requested != null || !Current(minuteClose)) return false;
        close = minuteClose;
        requested = context;
        return true;
    }

    internal bool Accepts(DateTimeOffset minuteClose) =>
        Retry == null || minuteClose == close && Current(close);

    private bool Current(DateTimeOffset at)
    {
        var age = clock.GetUtcNow() - at;
        return age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(1);
    }

    internal async Task RunAsync(Func<Task> evaluate)
    {
        try
        {
            await evaluate();
            Decided();
            if (requested == null || !Current(close)) return;
            Retry = requested;
            await evaluate();
        }
        catch
        {
            undoClaim?.Invoke();
            throw;
        }
    }
}

// Permit the next normal serial evaluation, once, only for a still-current
// close. A sustained outage cannot turn into a retry loop.
internal sealed class CandleClaimRecovery
{
    private DateTimeOffset? released;

    internal bool TryRelease(DateTimeOffset close, DateTimeOffset now)
    {
        if (now < close || now - close >= TimeSpan.FromMinutes(1) ||
            released.HasValue && released.Value >= close) return false;
        released = close;
        return true;
    }
}
