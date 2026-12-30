using TradingSystem.Application.Broker;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.Infrastructure.Execution;

// Never make an entry/management pass wait for the history loader. One in-flight
// read per reference. Back off after completion (including cancellation), not
// from when a long download started. A successful result lasts for its exact key.
internal sealed class EntryReferenceCache<TKey, TValue>(TimeProvider clock) where TValue : class
{
    private readonly object sync = new();
    private Task<TValue?>? work;
    private TKey? key;
    private DateTimeOffset retry;
    private int failures;

    internal TValue? Get(TKey requested, Func<Task<TValue?>> load)
    {
        lock (sync)
        {
            if (work is { IsCompleted: false }) return null;
            if (work != null && EqualityComparer<TKey>.Default.Equals(requested, key))
            {
                if (work.IsCompletedSuccessfully && work.Result is { } ready) return ready;
                if (clock.GetUtcNow() < retry) return null;
            }
            else failures = 0;
            key = requested;
            work = Task.Run(async () =>
            {
                try { return await load(); }
                finally
                {
                    lock (sync)
                        retry = clock.GetUtcNow().AddSeconds(10 << Math.Min(failures++, 3));
                }
            }, CancellationToken.None);
            return null;
        }
    }
}

internal static class EntryReferenceRecovery
{
    internal delegate Task<GrowwHistoricalCandles> Read(GrowwHistoricalCandleRequest request, CancellationToken token);

    // Prior sessions only. Each individual day must be complete on ONE source.
    // A successful HTTP response can still contain a missing day or a minute gap.
    internal static async Task<SortedDictionary<DateOnly, StrategyPriceBar[]>> WeekAsync(
        GrowwHistoricalCandleRequest request, Read primary, Read? backup, CancellationToken token,
        IReadOnlyDictionary<DateOnly, decimal>? known = null, Action<DateOnly, decimal>? remember = null)
    {
        var days = new SortedDictionary<DateOnly, StrategyPriceBar[]>();
        async Task Fetch(Read read, string provider, GrowwHistoricalCandleRequest range)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var response = await read(range, deadline.Token).WaitAsync(deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (response.Source != provider || response.IntervalInMinutes != 1) return;
                var bars = response.Candles.Select(c => new StrategyPriceBar(
                    GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp),
                    c.Open, c.High, c.Low, c.Close)).Where(b => b.OpenTimeUtc >= range.StartUtc &&
                        b.OpenTimeUtc < range.EndUtc);
                NiftyMomentumHistory.Merge(days, bars, request.EndUtc.AddMinutes(1));
                if (remember != null)
                    foreach (var (date, complete) in days)
                        remember(date, complete.Max(b => b.High) - complete.Min(b => b.Low));
            }
            catch (Exception e) when (!token.IsCancellationRequested && NiftyOptionWindow.Recoverable(e))
            {
                // A partial week is not a usable substitute for a full session.
            }
        }
        bool Needed(DateTimeOffset day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            && known?.ContainsKey(DateOnly.FromDateTime(day.UtcDateTime)) != true;
        if (known != null && !Enumerable.Range(0, 7).Select(i => request.StartUtc.AddDays(i))
                .Any(d => d.AddMinutes(375) <= request.EndUtc && Needed(d))) return days;
        await Fetch(primary, "Groww", request);
        // Upstox fetches one day per request and shares its per-symbol reader
        // with live data. Never queue a week or today's opening date behind it.
        if (backup != null)
        {
            for (var day = request.StartUtc; day.AddMinutes(375) <= request.EndUtc; day = day.AddDays(1))
            {
                if (!Needed(day) ||
                    days.ContainsKey(DateOnly.FromDateTime(day.UtcDateTime))) continue;
                await Fetch(backup, "Upstox", request with { StartUtc = day, EndUtc = day.AddMinutes(375) });
            }
        }
        token.ThrowIfCancellationRequested();
        return days;
    }
}
