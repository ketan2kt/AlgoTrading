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
    private TaskCompletionSource? pendingPanel;
    private DateTimeOffset pendingOpen;
    private int? pendingStrike;
    internal sealed record Binding(string Key, Instrument Instrument, int SignedStrike);
    internal sealed record Panel(long Generation, DateOnly Expiry, Dictionary<int, Binding> Contracts,
        Dictionary<int, Premium[]> Prices);
    internal sealed record Tick(long Sequence, DateTimeOffset At, DateTimeOffset Received, GrowwQuote Quote);
    internal sealed record Fill(EntryIntent Intent, Tick Tick, long Generation);
    internal sealed class WatchTrace
    {
        internal int Prints, Gaps, Stale, Reconnects;
        internal long Generation;
        internal int? FirstMs;
        internal int StartedMs;
        internal TimeSpan ScheduledWait;
        internal Fill? Signal;
        internal string Result = "ContractChanged";
        internal string Describe(EntryPlan plan, SensexContinuationEngine engine) =>
            $"{plan.Stage}: {Result}; start={StartedMs}ms, first={FirstMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}ms, " +
            $"fresh={Prints}, gaps={Gaps}, stale={Stale}, reconnects={Reconnects}, rejectedOffers={engine.RejectedOffers}.";
    }
    private sealed class Series(Binding contract)
    {
        internal Binding Contract { get; } = contract;
        internal readonly Dictionary<DateTimeOffset, Premium> Bars = [];
        internal readonly Queue<Tick> Prints = new();
        internal DateTimeOffset LatestTrade;
        internal readonly Dictionary<DateTimeOffset, DateTimeOffset> Publications = [];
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
                // Re-adding the very same Binding object after a removal still
                // creates a distinct subscription, unlike a transport reconnect.
                else next.Add(binding.Key, new(binding with { }));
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
            }
        }
    }

    internal void Bar(string key, DateTimeOffset start, DateTimeOffset published, Premium bar)
    {
        if (!bar.Valid || start.Ticks % TimeSpan.TicksPerMinute != 0 || published < start ||
            published >= start.AddMinutes(2)) return;
        lock (sync)
        {
            // A new forming minute can arrive before the previous final. Only
            // compare revisions of the same bar, including after reconnect.
            if (!contracts.TryGetValue(key, out var series) ||
                published < series.Publications.GetValueOrDefault(start)) return;
            series.Publications[start] = published;
            if (series.Publications.Count > 21) series.Publications.Remove(series.Publications.Keys.Min());
            // Upstox sends forming I1 rows too. Time passing (or reconnecting)
            // cannot promote one to a close. Keep only its in-minute OI.
            if (published < start.AddMinutes(1))
            {
                if (bar.Oi > 0) series.Interest[start] = bar.Oi;
                if (series.Interest.Count > 20) series.Interest.Remove(series.Interest.Keys.Min());
                return;
            }
            var oi = series.Interest.GetValueOrDefault(start, series.Bars.GetValueOrDefault(start).Oi);
            series.Bars[start] = bar with { Oi = oi };
            if (series.Bars.Count > 20) series.Bars.Remove(series.Bars.Keys.Min());
            if (pendingPanel != null && pendingOpen == start && Ready(start, pendingStrike))
            {
                pendingPanel.TrySetResult();
                pendingPanel = null;
            }
        }
    }

    private bool Ready(DateTimeOffset start, int? strike)
    {
        bool liquid = false, requested = strike == null;
        foreach (var series in contracts.Values)
        {
            if (!series.Bars.TryGetValue(start, out var value)) continue;
            liquid |= value.Liquid;
            requested |= strike == series.Contract.SignedStrike && value.Volume > 0;
            if (liquid && requested) return true;
        }
        return false;
    }

    internal Task? MissingOptions(DateTimeOffset start, int? strike)
    {
        lock (sync)
        {
            if (Ready(start, strike)) return null;
            if (pendingOpen != start || pendingStrike != strike)
            {
                pendingPanel?.TrySetResult();
                pendingPanel = null;
                pendingOpen = start;
                pendingStrike = strike;
            }
            return (pendingPanel ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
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
            if (generation != fill.Generation || panel.Expiry != plan.Expiry ||
                !panel.Contracts.TryGetValue(binding.SignedStrike, out var original) || !ReferenceEquals(original, binding) ||
                !contracts.TryGetValue(binding.Key, out var series) ||
                !ReferenceEquals(series.Contract, binding) || now < fill.Tick.Received || now - fill.Tick.At > Fresh ||
                now >= plan.Start.AddMinutes(1) || series.CurrentBook is not { } latest) return false;
            return latest.OfferPrice == fill.Intent.Ask && Tradable(latest) &&
                latest.LastPrice >= fill.Intent.Trigger;
        }
    }

    private static bool Tradable(GrowwQuote q) => q.Source == "Upstox" &&
        q.OfferQuantity > 0 && q.BidQuantity > 0 && q.BidPrice > 0 && q.OfferPrice >= q.BidPrice;

    internal async Task<Fill?> WatchAsync(Panel panel, Binding binding, SensexContinuationEngine engine,
        EntryPlan plan, CancellationToken token, WatchTrace? trace = null)
    {
        trace ??= new();
        trace.Generation = panel.Generation;
        trace.StartedMs = (int)(clock.GetUtcNow() - plan.Start).TotalMilliseconds;
        if (plan.Setup.Side * plan.Strike != binding.SignedStrike || plan.Expiry != panel.Expiry ||
            !panel.Contracts.TryGetValue(binding.SignedStrike, out var contract) || !ReferenceEquals(contract, binding))
            return null;

        var end = plan.Start.AddMinutes(1);
        long cursor = 0;
        var last = plan.Start;
        var received = plan.Start;
        var interrupted = false;
        void Gap()
        {
            if (interrupted) return;
            interrupted = true;
            trace.Gaps++;
            engine.BreakContinuity();
        }
        while (engine.Watching && clock.GetUtcNow() < end)
        {
            token.ThrowIfCancellationRequested();
            lock (sync)
            {
                if (!contracts.TryGetValue(binding.Key, out var series) || !ReferenceEquals(series.Contract, binding))
                    return null;
                if (generation != trace.Generation)
                {
                    trace.Generation = generation;
                    trace.Reconnects++;
                    Gap();
                }
                // The bounded queue contains only the last minute. Check the book
                // under the same lock as the crossing, but never wait under it.
                foreach (var tick in series.Prints)
                {
                    if (tick.Sequence <= cursor) continue;
                    cursor = tick.Sequence;
                    if (tick.At < plan.Start || tick.At >= end || !engine.Watching) continue;
                    var now = clock.GetUtcNow();
                    if (now >= end) break;
                    if (tick.At - last > Fresh || tick.Received - received > Fresh) Gap();
                    if (!engine.Watching) break;
                    if (tick.Received > now || now - tick.At > Fresh)
                    {
                        trace.Stale++;
                        Gap();
                        continue;
                    }
                    interrupted = false;
                    last = tick.At;
                    received = tick.Received;
                    trace.Prints++;
                    trace.FirstMs ??= (int)(tick.At - plan.Start).TotalMilliseconds;
                    var q = tick.Quote;
                    var valid = Tradable(q) && series.CurrentBook is { } book && Tradable(book) &&
                        book.OfferPrice == q.OfferPrice;
                    var print = new OptionPrint(plan.Expiry, plan.Strike, plan.Setup.Side, q.Source,
                        tick.At, q.LastPrice, valid ? q.OfferPrice!.Value : 0);
                    if (engine.Observe(print, now, Fresh, true, series.CurrentBook?.LastPrice) is not { } intent) continue;
                    trace.Result = "Confirmed";
                    var fill = new Fill(intent, tick, generation);
                    if (plan.Stage != RecoveryStage.Signal) return fill;
                    trace.Signal = fill;
                    return null;
                }
            }
            var at = clock.GetUtcNow();
            if (at - last > Fresh) Gap();
            if (!engine.Watching || at >= end) break;
            var remaining = end - at;
            var delay = remaining < Poll ? remaining : Poll;
            await Task.Delay(delay, clock, token);
            trace.ScheduledWait += delay;
        }
        trace.Result = plan.Stage == RecoveryStage.OpeningOffer ? "NoValidOpeningOffer" :
            trace.Prints == 0 ? "NoFreshTrades" : interrupted ? "TradeGapAtExpiry" :
            engine.HasDip ? "NoReboundInFinalSegment" : "NoDipInFinalSegment";
        engine.EndWatch();
        return null;
    }

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(75);
}
