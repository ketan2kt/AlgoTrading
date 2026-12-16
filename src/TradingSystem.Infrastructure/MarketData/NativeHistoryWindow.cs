using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// A successful warm-up need not reimport a week every 15 seconds. Only
// advance over consecutive persisted minutes; never infer a quiet candle.
// Periodically revisit the full range for late reports and prior sessions.
internal sealed class NativeHistoryWindow
{
    private sealed record Cursor(Guid Instrument, DateTimeOffset Session, DateTimeOffset Next, DateTimeOffset FullRead);
    private readonly Lock sync = new();
    private readonly Dictionary<(string Market, string Provider, string Segment), Cursor> cursors = new();

    internal DateTimeOffset Start(string market, string provider, string segment, Guid instrument,
        DateTimeOffset session, DateTimeOffset now)
    {
        lock (sync)
        {
            if (now >= session.AddMinutes(2) &&
                cursors.TryGetValue((market,provider,segment), out var c) && c.Instrument == instrument &&
                c.Session == session && c.Next <= now && now >= c.FullRead &&
                now - c.FullRead < TimeSpan.FromMinutes(15))
                return c.Next >= session.AddMinutes(2) ? c.Next.AddMinutes(-2) : session;
        }
        return session.AddDays(-7);
    }

    internal void Saved(string market, string provider, string segment, Guid instrument,
        DateTimeOffset session, DateTimeOffset now, DateTimeOffset requested, GrowwHistoricalCandles history)
    {
        if (history.Source != provider || history.IntervalInMinutes != 1 ||
            now < session.AddMinutes(1) || history.Candles.Count == 0) return;
        var current = new HashSet<DateTimeOffset>();
        foreach (var row in history.Candles)
        {
            var at = GrowwHistoricalCandleImporter.ParseIndiaTimestamp(row.SourceTimestamp);
            if (at >= session && at.AddMinutes(1) <= now) current.Add(at);
        }
        if (current.Count == 0) return;
        lock (sync)
        {
            var key = (market,provider,segment);
            var full = requested == session.AddDays(-7);
            var next = session;
            var lastFull = now;
            if (!full)
            {
                if (!cursors.TryGetValue(key, out var c) || c.Instrument != instrument || c.Session != session ||
                    requested > c.Next) return;
                next = c.Next;
                lastFull = c.FullRead;
            }
            while (current.Contains(next)) next = next.AddMinutes(1);
            cursors[key] = new(instrument, session, next, lastFull);
        }
    }
}
