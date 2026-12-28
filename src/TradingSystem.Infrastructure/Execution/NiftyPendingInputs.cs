namespace TradingSystem.Infrastructure.Execution;

// A pending input isn't a negative strategy decision. Re-enter the normal
// serial path only on a readiness transition or one bounded peer/price retry.
internal sealed class NiftyPendingInputs
{
    [Flags]
    internal enum Missing { None = 0, Peer = 1, History = 2, Candles = 4 }
    private DateTimeOffset minute, retryAt;
    private Missing waiting;
    private bool retried;

    internal bool Defer(DateTimeOffset end, DateTimeOffset now, Missing inputs)
    {
        if (minute != end)
        {
            minute = end;
            retried = false;
        }
        if (retried) inputs &= ~Missing.Candles;
        waiting = inputs;
        retryAt = now.AddMilliseconds(150);
        return waiting != 0 && now >= end && now < end.AddMinutes(1);
    }

    internal bool Ready(DateTimeOffset end, DateTimeOffset now, bool peer, bool history)
    {
        if (minute != end || now < end || now >= end.AddMinutes(1) || waiting == 0) return false;
        var retry = waiting.HasFlag(Missing.Candles) && now >= retryAt;
        if (!retry && !(peer && waiting.HasFlag(Missing.Peer)) &&
            !(history && waiting.HasFlag(Missing.History))) return false;
        if (retry) retried = true;
        waiting = 0;
        return true;
    }

    internal bool Pending(DateTimeOffset end) => minute == end && waiting != 0;
}
