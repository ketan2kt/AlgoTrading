using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// The initial and normal retry budgets are per minute/provider. Successful
// responses with unpublished bars have separate, bounded repair windows.
internal sealed class NiftyClosedMinuteRefresh(int retrySeconds = 15, int firstAttemptMs = 1000)
{
    private DateTimeOffset minute;
    private sealed class Attempt { public DateTimeOffset First; public int Count; public bool Done, Early, Near, Late; }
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

    // Both history readers insert immutable candles. Never let the backup
    // reader commit or acknowledge a placeholder before the real volume arrives.
    internal static GrowwHistoricalCandles PublishedFutures(GrowwHistoricalCandles history) =>
        history.Candles.All(c => c.Volume > 0) ? history :
            history with { Candles = history.Candles.Where(c => c.Volume > 0).ToArray() };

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

    // Keep the normal pair retry. Futures-only reads require a completed,
    // same-route publication miss, never an HTTP/DB failure.
    internal static bool SensexRepairWindow(double ms) => ms is >= 750 and < 2000 or >= 8500 and < 11000;

    internal bool RepairSensexFuture(DateTimeOffset now, string source, NativeMinuteTrace? trace,
        bool includeMissingCash = false)
    {
        if (source is not ("Groww" or "Upstox") || trace == null ||
            trace.Provider != source || trace.EndUtc != minute || CloseAt(now) != minute ||
            !providers.TryGetValue(source, out var attempt) || attempt.Done ||
            (trace.Retry ?? trace.First) is not { Failure: null, ProviderMismatch: false, CurrentFuture: false,
                FutureSavedMs: not null } last) return false;
        if (includeMissingCash)
        {
            if (!last.RequestedSpot || last.CurrentSpot != false || last.SpotSavedMs == null) return false;
        }
        else if (last.RequestedSpot && last.CurrentSpot != true) return false;
        var ms = (now - minute).TotalMilliseconds;
        if (!SensexRepairWindow(ms) || ms < last.FutureSavedMs) return false;
        if (ms < 2000 && attempt.Count == 1 && !attempt.Near && last.BeganMs < 750 &&
            (!attempt.Early || trace.Retry != null))
            attempt.Near = true;
        else if (ms >= 8500 && attempt.Count == 2 && !attempt.Late && last.BeganMs is >= 4000 and < 8000)
            attempt.Late = true;
        else return false;
        current = attempt;
        return true;
    }

    internal static bool PairRepairWindow(double ms) => ms is >= 800 and < 1500 or >= 8500 and < 11000;

    // Extra reads are for a verified publication miss only. Never retry an
    // HTTP error, a route change or a DB timeout on this faster path.
    internal bool RepairPair(DateTimeOffset now, NativeMinuteTrace? trace)
    {
        if (trace is not { Provider: "Upstox" } || trace.EndUtc != minute || CloseAt(now) != minute ||
            !providers.TryGetValue("Upstox", out var attempt) || attempt.Done ||
            (trace.Retry ?? trace.First) is not { Failure: null, ProviderMismatch: false,
                CurrentSpot: not null, CurrentFuture: not null } last ||
            last.CurrentSpot == true && last.CurrentFuture == true) return false;
        var ms = (now - minute).TotalMilliseconds;
        if (ms is >= 800 and < 1500 && !attempt.Near && last.BeganMs < 750)
            attempt.Near = true;
        else if (ms is >= 8500 and < 11000 && !attempt.Late && attempt.Count == 2 && last.BeganMs < 8000)
            attempt.Late = true;
        else return false;
        current = attempt;
        return true;
    }
}
