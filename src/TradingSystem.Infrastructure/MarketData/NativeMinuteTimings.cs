namespace TradingSystem.Infrastructure.MarketData;

// Offset from the exact candle close, not a broker/exchange print time.
// Evidence only. Keep first result and retry distinct; no I/O or polling.
internal sealed record NativeMinuteAttempt(int BeganMs, int? RequestedMs)
{
    public string? Failure { get; init; }
    public int? FailureMs { get; init; }
    public bool RequestedSpot { get; init; }
    public int? FutureReturnedMs { get; init; }
    public int? SpotReturnedMs { get; init; }
    public bool? CurrentFuture { get; init; }
    public string? FuturePublication { get; init; }
    public bool? CurrentSpot { get; init; }
    public int? FutureSavedMs { get; init; }
    public int? SpotSavedMs { get; init; }
    public bool ProviderMismatch { get; init; }
}

internal sealed record NativeMinuteTrace(string Provider, DateTimeOffset EndUtc,
    NativeMinuteAttempt First, NativeMinuteAttempt? Retry = null)
{
    // Snapshot only the other route's timings for this same close. No candle,
    // price or eligibility is ever transferred between providers.
    public string? OtherProvider { get; init; }
    public int? OtherStartedMs { get; init; }
    public string? OtherOutcome { get; init; }
    public string Stage
    {
        get
        {
            var last = Retry ?? First;
            var limit = SensexMinuteCache.Deadline.TotalMilliseconds;
            if (last.ProviderMismatch) return "ProviderChanged";
            if (last.BeganMs > limit)
            {
                if (First.ProviderMismatch && First.BeganMs <= limit) return "ProviderChanged";
                if (OtherStartedMs <= limit) return "LateProviderSwitch";
                return Retry == null ? "LateWorkerStart" : "RetryStartedLate";
            }
            if (last.Failure != null && last.FailureMs <= limit) return last.Failure;
            if (last.RequestedMs is null || last.RequestedMs > limit) return "InstrumentLookupLate";
            if (last.FutureReturnedMs is null || last.FutureReturnedMs > limit) return "FuturesHistoryPendingAtDeadline";
            if (last.CurrentFuture == false) return "LatestFuturesBarMissing";
            if (last.RequestedSpot && (last.SpotReturnedMs is null || last.SpotReturnedMs > limit))
                return "IndexHistoryPendingAtDeadline";
            if (last.CurrentSpot == false) return "LatestIndexBarMissing";
            if (last.FutureSavedMs is null || last.FutureSavedMs > limit ||
                last.RequestedSpot && (last.SpotSavedMs is null || last.SpotSavedMs > limit))
                return "ImportPendingAtDeadline";
            return "HistoryReadyWithinDeadline";
        }
    }
}

internal sealed class NativeMinuteTimings(TimeProvider clock)
{
    private readonly Lock sync = new();
    private readonly Dictionary<(string Market, string Provider), NativeMinuteTrace> latest = new();

    internal void Begin(string market, string provider, DateTimeOffset began, bool requestSpot = false,
        bool futureOnly = false)
    {
        var end = NiftyClosedMinuteRefresh.CloseAt(began);
        lock (sync)
        {
            var key = (market, provider);
            var attempt = new NativeMinuteAttempt((int)(began - end).TotalMilliseconds, null)
                { RequestedSpot = !futureOnly && (requestSpot || provider == "Upstox") };
            latest[key] = latest.TryGetValue(key, out var prior) && prior.EndUtc == end
                ? prior with { Retry = attempt } : new(provider, end, attempt);
        }
    }

    private int Elapsed(DateTimeOffset end) => (int)Math.Ceiling((clock.GetUtcNow() - end).TotalMilliseconds);

    internal void Requested(string market, string provider, DateTimeOffset began) =>
        Update(market, provider, began, (a, at) => a with { RequestedMs = at });

    internal void RequestSpot(string market, string provider, DateTimeOffset began) =>
        Update(market, provider, began, (a, _) => a with { RequestedSpot = true });

    // Existing same-provider cash was verified in the database. No external
    // request was made, so do not invent a history return or import time.
    internal void VerifiedStoredSpot(string market, string provider, DateTimeOffset began) =>
        Update(market, provider, began, (a, _) => a with { RequestedSpot = false, CurrentSpot = true });

    internal void Failed(string market, string provider, DateTimeOffset began, string reason) =>
        Update(market, provider, began, (a, at) => a.Failure != null ? a : a with { Failure = reason, FailureMs = at });

    internal void Record(string market, string provider, DateTimeOffset began, bool spot,
        bool saved, bool mismatch = false, bool? current = null, string? publication = null) =>
        Update(market, provider, began, (a, at) =>
        {
            if (saved)
                return spot ? a with { SpotSavedMs = at, CurrentSpot = current }
                    : a with { FutureSavedMs = at, CurrentFuture = current, FuturePublication = publication };
            return spot ? a with { SpotReturnedMs = at, ProviderMismatch = a.ProviderMismatch || mismatch }
                : a with { FutureReturnedMs = at, ProviderMismatch = a.ProviderMismatch || mismatch };
        });

    private void Update(string market, string provider, DateTimeOffset began,
        Func<NativeMinuteAttempt, int, NativeMinuteAttempt> apply)
    {
        var end = NiftyClosedMinuteRefresh.CloseAt(began);
        lock (sync)
        {
            var key = (market, provider);
            if (!latest.TryGetValue(key, out var trace) || trace.EndUtc != end) return;
            var a = apply(trace.Retry ?? trace.First, Elapsed(end));
            latest[key] = trace.Retry == null ? trace with { First = a } : trace with { Retry = a };
        }
    }

    internal NativeMinuteTrace? Read(string market, string provider, DateTimeOffset end)
    {
        lock (sync)
        {
            if (!latest.TryGetValue((market,provider), out var trace) || trace.EndUtc != end) return null;
            var peer = provider == "Groww" ? "Upstox" : "Groww";
            if (!latest.TryGetValue((market,peer), out var other) || other.EndUtc != end) return trace;
            return trace with
            {
                OtherProvider = peer, OtherStartedMs = other.First.BeganMs, OtherOutcome = other.Stage
            };
        }
    }
}
