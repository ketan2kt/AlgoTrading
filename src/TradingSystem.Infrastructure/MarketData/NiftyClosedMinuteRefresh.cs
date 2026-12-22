namespace TradingSystem.Infrastructure.MarketData;

// One initial attempt and one normal retry per minute/provider. The live
// reader may request a single early repair for an unpublished native bar.
internal sealed class NiftyClosedMinuteRefresh(int retrySeconds = 15, int firstAttemptMs = 1000)
{
    private DateTimeOffset minute;
    private sealed class Attempt { public DateTimeOffset First; public int Count; public bool Done, Early; }
    internal static bool EarlyRepair(DateTimeOffset first, DateTimeOffset now)
    {
        var end = CloseAt(now);
        return first >= end && first < end.AddMilliseconds(400) &&
            now >= end.AddMilliseconds(400) && now < end.AddMilliseconds(750);
    }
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

    internal bool Begin(DateTimeOffset now, string provider, bool repairMissing = false)
    {
        var close = CloseAt(now);
        if (close != minute)
        {
            minute = close;
            providers.Clear();
        }
        if (!providers.TryGetValue(provider, out current)) providers[provider] = current = new();
        if (repairMissing && provider is ("Upstox" or "Groww") && !current.Done && current.Count == 1 &&
            !current.Early && EarlyRepair(current.First, now))
        {
            current.Early = true;
            return true;
        }
        if (current.Done || current.Count >= 2 || now < close.AddMilliseconds(firstAttemptMs) ||
            current.Count == 1 && now < current.First.AddSeconds(retrySeconds)) return false;
        if (current.Count++ == 0) current.First = now;
        return true;
    }

    internal void Confirm() { if (current is not null) current.Done = true; }
}
