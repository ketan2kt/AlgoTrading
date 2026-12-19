using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// Only catalog-verified contracts from the direct full feed. No dashboard snapshots or synthetic fills.
internal sealed class SensexContinuationFeed(TimeProvider clock)
{
    internal static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2);
    private readonly Lock sync = new();
    private Dictionary<string, Series> contracts = [];
    private long generation;
    private long sequence;
    internal sealed record Binding(string Key, Instrument Instrument, int SignedStrike);
    internal sealed record Panel(long Generation, DateOnly Expiry, Dictionary<int, Binding> Contracts,
        Dictionary<int, Premium[]> Prices);
    internal sealed record Tick(long Sequence, DateTimeOffset At, DateTimeOffset Received, GrowwQuote Quote);
    internal sealed record Fill(EntryIntent Intent, Tick Tick);
    private sealed class Series(Binding contract)
    {
        internal Binding Contract { get; } = contract;
        internal readonly Dictionary<DateTimeOffset, Premium> Bars = [];
        internal readonly Queue<Tick> Prints = new();
        internal DateTimeOffset LatestTrade;
        internal DateTimeOffset LastPublication;
        internal GrowwQuote? CurrentBook;
        internal readonly Dictionary<DateTimeOffset, decimal> Interest = [];
    }

    internal string[] Keys { get { lock (sync) return contracts.Keys.ToArray(); } }
    internal bool Tracks(string key) { lock (sync) return contracts.ContainsKey(key); }

    internal void Track(IEnumerable<Binding> requested)
    {
        lock (sync)
        {
            var next = new Dictionary<string, Series>(StringComparer.Ordinal);
            foreach (var binding in requested)
            {
                if (contracts.TryGetValue(binding.Key, out var old) &&
                    old.Contract.Instrument.Id == binding.Instrument.Id &&
                    old.Contract.SignedStrike == binding.SignedStrike &&
                    old.Contract.Instrument.ExpiryDate == binding.Instrument.ExpiryDate)
                    next.Add(binding.Key, old);
                else next.Add(binding.Key, new(binding));
            }
            if (contracts.Count != 0 && !contracts.Values.Any(next.ContainsValue)) generation++;
            contracts = next;
        }
    }

    internal void Disconnect()
    {
        lock (sync)
        {
            generation++;
            foreach (var series in contracts.Values)
            {
                series.Prints.Clear();
                series.CurrentBook = null;
                series.LatestTrade = default;
                series.LastPublication = default;
            }
        }
    }

    internal void Bar(string key, DateTimeOffset start, DateTimeOffset published, Premium bar)
    {
        if (!bar.Valid || start.Ticks % TimeSpan.TicksPerMinute != 0 || published < start ||
            published >= start.AddMinutes(2)) return;
        lock (sync)
        {
            if (!contracts.TryGetValue(key, out var series) || published < series.LastPublication) return;
            series.LastPublication = published;
            // A late final I1 row can correct OHLCV, but must not bring next-minute OI backwards.
            var oi = published < start.AddMinutes(1) ? bar.Oi :
                series.Interest.GetValueOrDefault(start, series.Bars.GetValueOrDefault(start).Oi);
            series.Bars[start] = bar with { Oi = oi };
            if (series.Bars.Count > 20) series.Bars.Remove(series.Bars.Keys.Min());
        }
    }

    internal void Print(string key, DateTimeOffset at, DateTimeOffset received, GrowwQuote quote)
    {
        if (at > received || received - at > Fresh || quote.LastPrice <= 0) return;
        lock (sync)
        {
            if (!contracts.TryGetValue(key, out var series) || at < series.LatestTrade) return;
            // Book changes need not advance the trade timestamp. They can invalidate
            // an offer but must not generate a second trade or refresh its age.
            series.CurrentBook = quote;
            var minute = at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMinute));
            if (quote.OpenInterest is > 0 && received < minute.AddMinutes(1))
            {
                series.Interest[minute] = quote.OpenInterest.Value;
                if (series.Interest.Count > 20) series.Interest.Remove(series.Interest.Keys.Min());
            }
            if (at == series.LatestTrade) return;
            series.LatestTrade = at;
            series.Prints.Enqueue(new(++sequence, at, received, quote));
            while (series.Prints.Count > 512 || series.Prints.Peek().At < at.AddMinutes(-1))
                series.Prints.Dequeue();
        }
    }

    internal Panel? Snapshot(DateTimeOffset open, int r)
    {
        if (r is < 16 or >= 345 || open.AddMinutes(r) > clock.GetUtcNow()) return null;
        lock (sync)
        {
            if (contracts.Count == 0 || contracts.Values.First().Contract.Instrument.ExpiryDate is not { } expiry) return null;
            Dictionary<int, Premium[]> prices = [];
            Dictionary<int, Binding> bindings = [];
            foreach (var series in contracts.Values)
            {
                var b = series.Contract;
                if (b.Instrument.ExpiryDate != expiry || !bindings.TryAdd(b.SignedStrike, b)) return null;
                var rows = new Premium[r];
                for (int j = r - 1; j >= Math.Max(0, r - 20); j--)
                    rows[j] = series.Bars.GetValueOrDefault(open.AddMinutes(j));
                prices.Add(b.SignedStrike, rows);
            }
            return new(generation, expiry, bindings, prices);
        }
    }

    internal bool Current(Panel panel, Binding binding, EntryPlan plan, Fill fill, DateTimeOffset now)
    {
        lock (sync)
        {
            if (generation != panel.Generation || !contracts.TryGetValue(binding.Key, out var series) ||
                series.Contract != binding || now < fill.Tick.Received || now - fill.Tick.At > Fresh ||
                now >= plan.Start.AddMinutes(1) || series.CurrentBook is not { } latest) return false;
            return latest.OfferPrice == fill.Intent.Ask && Tradable(latest) &&
                latest.LastPrice >= fill.Intent.Trigger;
        }
    }

    private static bool Tradable(GrowwQuote q) => q.Source == "Upstox" &&
        q.OfferQuantity > 0 && q.BidQuantity > 0 && q.BidPrice > 0 && q.OfferPrice >= q.BidPrice;

    internal async Task<Fill?> WatchAsync(Panel panel, Binding binding, SensexContinuationEngine engine,
        EntryPlan plan, CancellationToken token)
    {
        if (plan.Setup.Side * plan.Strike != binding.SignedStrike || plan.Expiry != panel.Expiry ||
            !panel.Contracts.TryGetValue(binding.SignedStrike, out var contract) || contract != binding)
            return null;
        long cursor = 0;
        var last = plan.Start;
        while (engine.Watching && clock.GetUtcNow() < plan.Start.AddMinutes(1))
        {
            token.ThrowIfCancellationRequested();
            Tick[] batch;
            lock (sync)
            {
                if (generation != panel.Generation || !contracts.TryGetValue(binding.Key, out var series) ||
                    series.Contract != binding) return null;
                batch = series.Prints.Where(t => t.Sequence > cursor && t.At >= plan.Start).ToArray();
            }
            foreach (var tick in batch)
            {
                cursor = tick.Sequence;
                last = tick.At;
                var q = tick.Quote;
                var print = new OptionPrint(plan.Expiry, plan.Strike, plan.Setup.Side, q.Source,
                    tick.At, q.LastPrice, Tradable(q) ? q.OfferPrice!.Value : 0);
                if (engine.Observe(print, tick.Received, Fresh, true) is { } intent)
                {
                    var fill = new Fill(intent, tick);
                    if (!Current(panel, binding, plan, fill, clock.GetUtcNow()))
                    {
                        engine.Cancel();
                        return null;
                    }
                    // A confirmed first watch only arms the next minute. It is
                    // never a fill, even when the eventual strike is the same.
                    return plan.Stage == RecoveryStage.Signal ? null : fill;
                }
                if (!engine.Watching) return null;
            }
            if (clock.GetUtcNow() - last > Fresh) return null;
            await Task.Delay(TimeSpan.FromMilliseconds(75), clock, token);
        }
        return null;
    }
}
