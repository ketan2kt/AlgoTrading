using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class SensexContinuationFeed
{
    internal sealed record Seed(Binding Contract, long Generation, DateTimeOffset End);

    // Match the decision's nine valid closes in the most recent ten minutes.
    // The window moves even when the feed doesn't deliver a new close.
    private static bool EnoughHistory(Series s, DateTimeOffset end)
    {
        var from = end.AddMinutes(-10);
        return s.Bars.Count(kv => kv.Key >= from && kv.Key < end && kv.Value.Valid) >= 9;
    }

    private static bool CanReadHistory(Series s, DateTimeOffset end) =>
        s.NextHistoryRead <= end && (s.DeferOptionalHistoryUntil <= end || !EnoughHistory(s, end));

    internal Seed[] MissingHistory(DateTimeOffset open, DateTimeOffset end)
    {
        lock (sync)
        {
            if (end < open.AddMinutes(2) || end > clock.GetUtcNow() || end >= open.AddMinutes(345)) return [];
            var from = Math.Max(-16, (int)(open-end).TotalMinutes);
            return contracts.Values.Where(s => CanReadHistory(s, end) && Enumerable.Range(from, -1-from)
                    .Any(j => !s.Bars.ContainsKey(end.AddMinutes(j))))
                .Select(s => new Seed(s.Contract, generation, end)).ToArray();
        }
    }

    internal bool Reserve(Seed seed)
    {
        lock (sync)
        {
            if (seed.Generation != generation || !contracts.TryGetValue(seed.Contract.Key, out var s) ||
                !ReferenceEquals(seed.Contract, s.Contract) || !CanReadHistory(s, seed.End)) return false;
            s.NextHistoryRead = seed.End.AddMinutes(1);
            return true;
        }
    }

    internal int Restore(Seed seed, DateTimeOffset open, IReadOnlyList<GrowwHistoricalCandle> rows)
    {
        // Never provide the signal-minute close, a tick, a book, or a confirmation.
        // Those still go through the current-minute verification path.
        var candidates = rows.GroupBy(c => GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp))
            .Where(g => g.Key >= open && g.Key >= seed.End.AddMinutes(-20) &&
                g.Key < seed.End.AddMinutes(-1) && g.Key.Ticks % TimeSpan.TicksPerMinute == 0 && g.Count() == 1)
            .ToArray();
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (now < seed.End || now >= seed.End.AddMinutes(1) || seed.Generation != generation ||
                !contracts.TryGetValue(seed.Contract.Key, out var s) || !ReferenceEquals(seed.Contract, s.Contract))
                return 0;
            var added = 0;
            foreach (var group in candidates)
            {
                var row = group.First();
                var bar = new Premium(row.Open, row.High, row.Low, row.Close, row.Volume,
                    s.Interest.GetValueOrDefault(group.Key, row.OpenInterest ?? 0));
                if (row.Volume > 0 && bar.Valid && s.Bars.TryAdd(group.Key, bar)) added++;
            }
            while (s.Bars.Count > 20) s.Bars.Remove(s.Bars.Keys.Min());
            // Normal thin strikes can have genuine holes. Do not repeatedly
            // download them while the stream already has enough context.
            if (EnoughHistory(s, seed.End))
                s.DeferOptionalHistoryUntil = seed.End.AddMinutes(5);
            return added;
        }
    }
}
