using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class WorkspaceFuturesPressureCache
{
    // A different observable, not PressureWindow. Queue additions/removals are
    // not transactions and must never be used to complete missing executions.
    private sealed class BookFlow
    {
        private readonly record struct Point(long Second, DateTimeOffset At, decimal Bid, long BidSize,
            decimal Ask, long AskSize);
        private readonly Point[] ring = new Point[905];
        private readonly Dictionary<int, (DateTimeOffset End, WorkspaceBookPressure? Value)> recent = new(3);
        private DateTimeOffset latest;

        public void Clear()
        {
            if (latest == default) return;
            Array.Clear(ring);
            recent.Clear();
            latest = default;
        }

        public void Add(DateTimeOffset at, DateTimeOffset received, decimal? bid, long? bidSize,
            decimal? ask, long? askSize)
        {
            if (at < latest || !InSession(at) || at > received || received - at > TimeSpan.FromSeconds(2) ||
                at.ToUnixTimeSeconds() / 60 != received.ToUnixTimeSeconds() / 60) return;
            if (bid is not > 0 || ask is null or >= 1_000_000_000 || ask <= bid ||
                bidSize is not > 0 || askSize is not > 0)
            {
                Clear();
                return;
            }
            if (at == latest) return;
            var second = at.ToUnixTimeSeconds();
            if (second < received.ToUnixTimeSeconds()) recent.Clear();
            // One observation per exchange second, regardless of broker burst rate.
            ring[second % ring.Length] = new(second, at, bid.Value, bidSize.Value, ask.Value, askSize.Value);
            latest = at;
        }

        public WorkspaceBookPressure? Read(string contract, string provider, DateTimeOffset end, int minutes)
        {
            if (latest == default || end - latest > TimeSpan.FromSeconds(8)) return null;
            if (recent.TryGetValue(minutes, out var hit) && hit.End == end) return hit.Value;
            var value = Evaluate(contract, provider, end, minutes);
            recent[minutes] = (end, value);
            return value;
        }

        private WorkspaceBookPressure? Evaluate(string contract, string provider, DateTimeOffset end, int minutes)
        {
            var finish = end.ToUnixTimeSeconds();
            var start = finish - minutes * 60;
            decimal bids = 0, offers = 0;
            int count = 0, samples = 0, weakest = 60;
            var lastChange = DateTimeOffset.FromUnixTimeSeconds(start);
            Point prior = default;
            DateTimeOffset lastAt = default;
            for (var s = start; s < finish; ++s)
            {
                var p = ring[s % ring.Length];
                if (p.Second == s)
                {
                    if (prior.At != default && (p.Bid != prior.Bid || p.Ask != prior.Ask ||
                        p.BidSize != prior.BidSize || p.AskSize != prior.AskSize))
                    {
                        if (p.At - lastChange > TimeSpan.FromSeconds(8)) return null;
                        // Best-price order flow imbalance. Compare sizes only at
                        // the same price; when a quote moves, count the queue
                        // that joined or left the best level, never both.
                        decimal bid = p.Bid > prior.Bid ? p.BidSize : p.Bid < prior.Bid ? -prior.BidSize :
                            p.BidSize - prior.BidSize;
                        decimal ask = p.Ask < prior.Ask ? p.AskSize : p.Ask > prior.Ask ? -prior.AskSize :
                            p.AskSize - prior.AskSize;
                        bids += Math.Max(0, bid) + Math.Max(0, -ask);
                        offers += Math.Max(0, ask) + Math.Max(0, -bid);
                        count++;
                        lastChange = p.At;
                        lastAt = p.At;
                    }
                    prior = p;
                }
                if ((s - start + 1) % 60 != 0) continue;
                // Every minute must independently have changes in >=40% of
                // seconds, no long blind interval, and a fresh final change.
                if (count < 24 || DateTimeOffset.FromUnixTimeSeconds(s + 1) - lastChange > TimeSpan.FromSeconds(8)) return null;
                weakest = Math.Min(weakest, count);
                samples += count;
                count = 0;
            }
            if (bids + offers == 0 || end - lastAt > TimeSpan.FromSeconds(8)) return null;
            return new(minutes, lastAt, provider, contract, (int)decimal.Round(100 * bids / (bids + offers)),
                samples, weakest * 100 / 60);
        }
    }

    internal WorkspaceBookPressure? BookAtClose(string market, DateTimeOffset end, int minutes = 5)
    {
        var now = clock.GetUtcNow();
        if (minutes is not (1 or 5 or 15) || end > now || now - end > FuturesPressureEntryPolicy.Validity ||
            !InSession(end.AddTicks(-1))) return null;
        lock (gate)
        {
            series.TryGetValue((market, "Upstox"), out var primary);
            series.TryGetValue((market, "Groww"), out var backup);
            if (primary != null && backup != null && primary.Contract != backup.Contract) return null;
            var a = primary?.Flow?.Read(primary.Contract, "Upstox", end, minutes);
            var b = backup?.Flow?.Read(backup.Contract, "Groww", end, minutes);
            if (a == null) return b;
            if (b == null) return a;
            if ((a.BidPercent - 50) * (b.BidPercent - 50) < 0) return null;
            return b.MinimumCoverage > a.MinimumCoverage ? b : a;
        }
    }

    internal IReadOnlyList<WorkspaceBookPressure>? BookReadings(string market)
    {
        var now = clock.GetUtcNow();
        if (!InSession(now)) return null;
        var end = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds());
        List<WorkspaceBookPressure>? rows = null;
        foreach (var minutes in (ReadOnlySpan<int>)[1, 5, 15])
            if (BookAtClose(market, end, minutes) is { } row && now - row.AsOfUtc <= TimeSpan.FromSeconds(8))
                (rows ??= new(3)).Add(row);
        return rows;
    }
}
