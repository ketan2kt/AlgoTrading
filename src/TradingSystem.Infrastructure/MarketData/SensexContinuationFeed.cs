using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// Only catalog-verified contracts from the direct full feed and same-source recovery.
// No dashboard quotes or synthetic fills.
internal sealed partial class SensexContinuationFeed(TimeProvider clock, ISensexOptionSnapshots? snapshots = null,
    NiftyDecisionFeed? wake = null)
{
    internal static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2);
    private readonly Lock sync = new();
    private Dictionary<string, Series> contracts = [];
    private long generation;
    private long sequence;
    private TaskCompletionSource? pendingPanel;
    private DateTimeOffset pendingOpen;
    private int? pendingStrike;
    private sealed record CloseWait(DateTimeOffset Start, IReadOnlySet<int> Keys, TaskCompletionSource Signal);
    private CloseWait? closeWait;
    internal sealed record Binding(string Key, Instrument Instrument, int SignedStrike);
    internal sealed record Panel(long Generation, DateOnly Expiry, Dictionary<int, Binding> Contracts,
        Dictionary<int, Premium[]> Prices);

    // Observe the actual chain lookups without duplicating the engine's choice
    // of side, ATM, confirmation or comparison strikes in the feed.
    internal sealed class ObservedChain(Panel panel) : IReadOnlyDictionary<int, Premium[]>
    {
        private readonly HashSet<int> missing = [];
        private readonly HashSet<int> available = [];
        private readonly HashSet<int> absent = [];
        // Diagnostic only. Include only lookups actually made by the current
        // scoring pass, not every subscribed strike or a previous retry.
        internal int[] ReadStrikes => available.Order().ToArray();
        internal int[] UnavailableStrikes => missing.Concat(absent).Order().ToArray();
        internal Dictionary<int,int> HistoryShortfalls() => available
            .Select(k => (Key: k, Valid: panel.Prices[k].TakeLast(10).Count(p => p.Valid)))
            .Where(x => x.Valid < 9).ToDictionary(x => x.Key, x => x.Valid);
        internal IReadOnlySet<int> Missing => missing;
        public bool TryGetValue(int key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out Premium[] value)
        {
            if (!panel.Prices.TryGetValue(key, out value)) { absent.Add(key); return false; }
            if (!value[^1].Valid) missing.Add(key);
            else available.Add(key);
            return true;
        }
        public Premium[] this[int key] => TryGetValue(key, out var rows) ? rows : throw new KeyNotFoundException();
        public IEnumerable<int> Keys => panel.Prices.Keys;
        public IEnumerable<Premium[]> Values => panel.Prices.Values;
        public int Count => panel.Prices.Count;
        public bool ContainsKey(int key) => panel.Prices.ContainsKey(key);
        public IEnumerator<KeyValuePair<int, Premium[]>> GetEnumerator() => panel.Prices.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    internal sealed record Tick(long Sequence, DateTimeOffset At, DateTimeOffset Received, GrowwQuote Quote);
    internal sealed record Fill(EntryIntent Intent, Tick Tick, long Generation);
    internal sealed class WatchTrace
    {
        internal int Prints, Gaps, Stale, Reconnects;
        internal long Generation;
        internal int? FirstMs;
        internal int StartedMs;
        internal int BookReads, BookTrades;
        internal string? BookResult;
        internal TimeSpan ScheduledWait;
        internal Fill? Signal;
        internal string Result = "ContractChanged";
        internal string Describe(EntryPlan plan, SensexContinuationEngine engine) =>
            $"{plan.Stage}: {Result}; start={StartedMs}ms, first={FirstMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}ms, " +
            $"fresh={Prints}, gaps={Gaps}, stale={Stale}, reconnects={Reconnects}, rejectedOffers={engine.RejectedOffers}, " +
            $"backupReads={BookReads}, backupTrades={BookTrades}, backupResult={BookResult ?? "none"}.";
    }
    private sealed class Series(Binding contract)
    {
        internal Binding Contract { get; } = contract;
        internal readonly Dictionary<DateTimeOffset, Premium> Bars = [];
        internal readonly Queue<Tick> Prints = new();
        internal DateTimeOffset LatestTrade;
        internal DateTimeOffset NextBookRead;
        internal DateTimeOffset NextHistoryRead;
        internal DateTimeOffset DeferOptionalHistoryUntil;
        internal readonly Dictionary<DateTimeOffset, DateTimeOffset> Publications = [];
        internal GrowwQuote? CurrentBook;
        internal LastMinute? Tail;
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
            if (closeWait != null && (contracts.Count != next.Count ||
                contracts.Any(kv => !ReferenceEquals(kv.Value, next.GetValueOrDefault(kv.Key)))))
                closeWait.Signal.TrySetResult();
            contracts = next;
        }
    }

    internal void Disconnect()
    {
        lock (sync)
        {
            generation++;
            closeWait?.Signal.TrySetResult();
            foreach (var series in contracts.Values)
            {
                series.Prints.Clear();
                series.CurrentBook = null;
                series.Tail = null;
                series.LatestTrade = default;
            }
        }
    }

    internal void Bar(string key, DateTimeOffset start, DateTimeOffset published, Premium bar,
        TradeStamp? stamp = null)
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
                SaveTail(series, start, published, bar, stamp);
                if (bar.Oi > 0) series.Interest[start] = bar.Oi;
                if (series.Interest.Count > 20) series.Interest.Remove(series.Interest.Keys.Min());
                return;
            }
            var oi = series.Interest.GetValueOrDefault(start, series.Bars.GetValueOrDefault(start).Oi);
            var firstClose = !series.Bars.ContainsKey(start);
            series.Bars[start] = bar with { Oi = oi };
            if (firstClose && batchEnd == start.AddMinutes(1) && deferred.Remove(series.Contract.SignedStrike)
                && clock.GetUtcNow() < batchEnd.AddSeconds(4))
                wake?.WakeSensex();
            if (firstClose && batchEnd == start.AddMinutes(1) && lateNeeded.Remove(series.Contract.SignedStrike)
                && clock.GetUtcNow() >= batchEnd.AddSeconds(4) && clock.GetUtcNow() < batchEnd.AddMinutes(1))
                wake?.WakeSensex();
            if (firstClose && closeWait?.Start == start && closeWait.Keys.Contains(series.Contract.SignedStrike))
                closeWait.Signal.TrySetResult();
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

    internal async Task<Panel?> NextClosedPanelAsync(Panel panel, DateTimeOffset open, int r,
        IReadOnlySet<int> missing, CancellationToken token, bool comparisonOnly = false)
    {
        token.ThrowIfCancellationRequested();
        var start = open.AddMinutes(r - 1);
        var deadline = comparisonOnly ? open.AddMinutes(r).AddMilliseconds(720) : open.AddMinutes(r).AddSeconds(4);
        bool SamePanel() => generation == panel.Generation && contracts.Count == panel.Contracts.Count &&
            panel.Contracts.Values.All(b => ReferenceEquals(contracts.GetValueOrDefault(b.Key)?.Contract, b));
        bool ReadyNow() => missing.Any(k => panel.Contracts.TryGetValue(k, out var b) &&
            !panel.Prices[k][^1].Valid && contracts[b.Key].Bars.ContainsKey(start));
        CloseWait wait;
        TimeSpan remaining;
        lock (sync)
        {
            remaining = deadline - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero || missing.Count == 0 || !SamePanel()) return null;
            // A final can arrive during scoring. Check and register atomically.
            if (ReadyNow()) return Snapshot(open, r);
            if (closeWait != null) return null; // One serial entry lane.
            closeWait = wait = new(start, missing, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        try { await wait.Signal.Task.WaitAsync(remaining, clock, token); }
        catch (TimeoutException) { return null; }
        finally { lock (sync) closeWait = null; }
        token.ThrowIfCancellationRequested();
        lock (sync)
            return clock.GetUtcNow() < deadline && SamePanel() && ReadyNow() ? Snapshot(open, r) : null;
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

    // Read-only mirror of the lifetime of a watch. Parallel signal and offer
    // watches own separate leases, including on early return or cancellation.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<DisplayLease, WorkspaceEntryWatch> display = new();
    private sealed class DisplayLease(SensexContinuationFeed owner, CancellationToken token) : IDisposable
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal CancellationToken Token => stop.Token;
        public void Dispose()
        {
            owner.display.TryRemove(this, out _);
            stop.Cancel();
            stop.Dispose();
        }
    }
    internal WorkspaceEntryWatch? DisplayWatch(DateTimeOffset now) => display.Values
        .Where(x => x.StartUtc <= now && now - x.StartUtc < TimeSpan.FromMinutes(1))
        .OrderByDescending(x => x.StartUtc).ThenBy(x => x.Stage == "Signal").FirstOrDefault();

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
        using var lease = new DisplayLease(this, token);
        display[lease] = new(plan.Start, plan.Strike, plan.Setup.Side > 0 ? "CE" : "PE", plan.Stage.ToString());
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
            // A REST snapshot cannot prove that its trade was the opening trade.
            if (plan.Stage != RecoveryStage.OpeningOffer && snapshots != null)
                _ = RecoverTradeAsync(binding, plan.Start, snapshots, trace, lease.Token);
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
