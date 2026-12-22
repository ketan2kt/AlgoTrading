namespace TradingSystem.Infrastructure.MarketData;

// At most two history attempts per minute per provider, even if feeds switch
// repeatedly: one after close and one retry if the bar was not published.
internal sealed class NiftyClosedMinuteRefresh(int retrySeconds = 15, int firstAttemptMs = 1000)
{
    private DateTimeOffset minute;
    private sealed class Attempt { public DateTimeOffset First; public int Count; public bool Done; }
    private readonly Dictionary<string, Attempt> providers = new(StringComparer.Ordinal);
    private Attempt? current;

    internal static DateTimeOffset CloseAt(DateTimeOffset now) =>
        DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60);

    // Bring forward only a successful poll's normal wait. Leave retry/backoff
    // alone and avoid a burst if the last request straddled the boundary.
    internal static TimeSpan AlignQuoteDelay(DateTimeOffset now, TimeSpan normal)
    {
        var until = CloseAt(now).AddMinutes(1).AddMilliseconds(25) - now;
        return until < normal ? TimeSpan.FromTicks(Math.Max(until.Ticks, TimeSpan.TicksPerMillisecond * 250)) : normal;
    }

    internal bool Begin(DateTimeOffset now, string provider)
    {
        var close = CloseAt(now);
        if (close != minute)
        {
            minute = close;
            providers.Clear();
        }
        if (!providers.TryGetValue(provider, out current)) providers[provider] = current = new();
        if (current.Done || current.Count >= 2 || now < close.AddMilliseconds(firstAttemptMs) ||
            current.Count == 1 && now < current.First.AddSeconds(retrySeconds)) return false;
        if (current.Count++ == 0) current.First = now;
        return true;
    }

    internal void Confirm() { if (current is not null) current.Done = true; }
}
