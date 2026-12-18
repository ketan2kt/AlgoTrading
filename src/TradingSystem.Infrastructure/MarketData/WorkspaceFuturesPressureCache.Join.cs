namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class WorkspaceFuturesPressureCache
{
    private sealed partial class Series
    {
        // Prices and depth have independent delivery queues. A delayed depth
        // frame may predate an already observed single-step execution. Keep a
        // bounded queue for this minute only; the denominator is already paid.
        private readonly record struct Print(DateTimeOffset At, DateTimeOffset End, decimal Price, decimal Size);
        private readonly Queue<Print> pending = new();

        private void AwaitBook(DateTimeOffset at, DateTimeOffset end, decimal price, decimal size)
        {
            while (pending.TryPeek(out var first) && (first.End != end || at - first.At > TimeSpan.FromSeconds(2)))
                pending.Dequeue();
            if (pending.Count == 64) pending.Dequeue();
            pending.Enqueue(new(at, end, price, size));
        }

        public void FinishPending(DateTimeOffset through, DateTimeOffset received)
        {
            // An ordered book update at/after the trade closes the search.
            // Its prices are NEVER used to decide the side of that trade.
            while (pending.TryPeek(out var p) && (p.At <= through || received >= p.End ||
                received - p.At > TimeSpan.FromSeconds(2)))
            {
                pending.Dequeue();
                if (through < p.At || received < p.At || received >= p.End ||
                    received - p.At > TimeSpan.FromSeconds(2) ||
                    !history.TryGetValue(p.End, out var m) || m.IncompleteReason != null) continue;
                var before = Before(p.At);
                if (before.Bid is not > 0 || before.Ask == null || before.Ask <= before.Bid ||
                    received - before.At > TimeSpan.FromSeconds(2)) continue;
                var buy = p.Price >= before.Ask ? p.Size : 0m;
                var sell = p.Price <= before.Bid ? p.Size : 0m;
                m.MissingBook--;
                if (buy + sell == 0) { m.InsideSpread++; continue; }
                m.Samples++;
                m.RecoveredBooks++;
                m.Buy += buy;
                m.Sell += sell;
                if (m.Last < p.At) m.Last = p.At;
                foreach (var bucket in buckets) bucket.Attribute(p.At, buy, sell);
            }
        }
    }
}
