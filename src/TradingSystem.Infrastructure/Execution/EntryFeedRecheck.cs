namespace TradingSystem.Infrastructure.Execution;

// One synchronous re-evaluation in the existing serial lane. Never schedule a
// second order, retry a broker submission or carry a retry into another minute.
internal sealed class EntryFeedRecheck<T>(TimeProvider clock) where T : class
{
    private DateTimeOffset close;
    private T? requested;
    internal T? Retry { get; private set; }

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
        await evaluate();
        if (requested == null || !Current(close)) return;
        Retry = requested;
        await evaluate();
    }
}
