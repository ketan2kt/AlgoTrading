using System.Threading.Channels;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// Provider-specific windows notify each entry lane over its own bounded channel.
internal sealed partial class NiftyDecisionFeed
{
    internal static readonly string SensexKey = UpstoxReplayBackupCapture.IndexKey("SENSEX")!;
    private readonly StreamMinuteWindow indexWindow = new(false), futureWindow = new(true),
        sensexWindow = new(false);
    private readonly Channel<bool> sensexReady = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private DateTimeOffset sensexNotified, sensexStored;
    private string? sensexStoredSource;
    private long sensexVersion;
    private DateTimeOffset upstoxCash;
    private Bar? sensexBar;
    private (string Source, DateTimeOffset End, TaskCompletionSource<bool> Arrival)? waitingPeer;

    // Register before the SQL snapshot so a commit racing the read cannot
    // vanish. The notification never supplies a price: re-read the durable
    // row, including when history won a unique-key race against the poller.
    internal Task<bool> PeerCommit(string source, DateTimeOffset end)
    {
        lock (sync)
        {
            if (storedClose == end && storedProvider == source || source == "Groww" && growwCash == end ||
                source == "Upstox" && upstoxCash == end)
                return Task.FromResult(true);
            if (waitingPeer is { } current && current.Source == source && current.End == end)
                return current.Arrival.Task;
            waitingPeer?.Arrival.TrySetResult(false);
            var arrival = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waitingPeer = (source, end, arrival);
            return arrival.Task;
        }
    }

    internal void CashCommitted(string source, DateTimeOffset end)
    {
        if (source is "Groww" or "Upstox") For(source).NoteCommit(end);
        if (source == "Groww") { GrowwClosed(true, end); return; }
        lock (sync)
        {
            if (source != "Upstox" || end != NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow())) return;
            upstoxCash = end;
            PublishPeerCommit(source, end);
        }
    }

    private void PublishPeerCommit(string source, DateTimeOffset end)
    {
        if (waitingPeer is not { } pending || pending.End != end || pending.Source != source) return;
        waitingPeer = null;
        pending.Arrival.TrySetResult(true);
    }


    internal ValueTask<bool> WaitSensexAsync(CancellationToken token) => sensexReady.Reader.ReadAsync(token);
    internal void WakeSensex() => sensexReady.Writer.TryWrite(true);

    // Commit notification only. The consumer must re-read the same dated
    // contract and minute from the DB, never this provider's last known volume.
    private readonly Dictionary<string, (Guid Id, DateTimeOffset Close)> sensexFutures = new();
    private (string Source, Guid Id, DateTimeOffset Close, TaskCompletionSource<bool> Ready)? watchedFuture;

    // A dip watch already owns the entry lane. Notify it separately without
    // consuming the normal close channel or starting another entry writer.
    internal Task<bool> SensexFutureCommit(string source, Guid id, DateTimeOffset end)
    {
        lock (sync)
        {
            if (end != NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow())) return Task.FromResult(false);
            if (sensexFutures.GetValueOrDefault(source) == (id, end)) return Task.FromResult(true);
            if (watchedFuture is { } prior)
            {
                if (prior.Source == source && prior.Id == id && prior.Close == end) return prior.Ready.Task;
                prior.Ready.TrySetResult(false);
            }
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            watchedFuture = (source, id, end, ready);
            return ready.Task;
        }
    }

    internal void SensexFutureStored(string source, Guid id, DateTimeOffset end)
    {
        lock (sync)
        {
            if (source is not ("Groww" or "Upstox") || id == Guid.Empty ||
                end != NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow()) ||
                sensexFutures.GetValueOrDefault(source) == (id, end)) return;
            sensexFutures[source] = (id, end);
            if (watchedFuture is { } pending && pending.Source == source &&
                pending.Id == id && pending.Close == end)
            {
                watchedFuture = null;
                pending.Ready.TrySetResult(true);
            }
            WakeSensex();
        }
    }

    internal bool HasSensexFuture(string source, Guid id, DateTimeOffset end)
    {
        lock (sync) return end == NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow()) &&
            sensexFutures.GetValueOrDefault(source) == (id, end);
    }

    internal void ResetSensex()
    {
        lock (sync)
        {
            Receipts.Reset(SensexKey);
            sensexWindow.Reset();
            sensexBar = null;
            sensexNotified = default;
            sensexVersion++;
        }
    }

    internal void Print(string key, DateTimeOffset at, DateTimeOffset received, decimal price, long? cumulative,
        DateTimeOffset? published = null)
    {
        lock (sync)
        {
            if (key == SensexKey)
            {
                sensexWindow.Add(at, received, price, null);
                var now = clock.GetUtcNow();
                CheckSensex(now, NiftyClosedMinuteRefresh.CloseAt(now));
            }
            else if (key == CashKey) indexWindow.Add(at, received, price, null);
            else if (key == futureKey)
            {
                if (price > 0 && cumulative is > 0 && at <= (published ?? at) &&
                    (published ?? at) <= received &&
                    (lastFutureTrade == null || lastFutureTrade.Value.Epoch <= at.ToUnixTimeMilliseconds()))
                    lastFutureTrade = new(at.ToUnixTimeMilliseconds(), price, cumulative.Value);
                futureWindow.Add(published ?? at, received, price, cumulative, at);
            }
        }
    }


    internal bool GrowwFuture(string key, DateTimeOffset at, DateTimeOffset received, decimal? price, long? total)
    {
        lock (sync)
        {
            if (provider != "Groww" || futureKey != key || futureId == Guid.Empty) return false;
            futureWindow.AddGroww(at, received, price, total);
            return price > 0 && total > 0;
        }
    }

    internal void SensexStored(string source, DateTimeOffset end)
    {
        lock (sync)
        {
            if ((routing != null && routing.GetSource("SENSEX") != source) ||
                end != NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow()) ||
                sensexStored == end && sensexStoredSource == source) return;
            sensexStored = end;
            sensexStoredSource = source;
            sensexReady.Writer.TryWrite(true);
        }
    }

    // Driven by the existing in-memory minute clock. No broker or DB calls.
    internal void Pulse()
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            var end = NiftyClosedMinuteRefresh.CloseAt(now);
            if (now - end > SensexMinuteCache.Deadline) return;
            CheckReady();
            CheckSensex(now, end);
        }
    }

    private void CheckSensex(DateTimeOffset now, DateTimeOffset end)
    {
        if (sensexNotified >= end || routing != null && routing.GetSource("SENSEX") != provider ||
            Closed(sensexBar, sensexWindow, now)?.Start.AddMinutes(1) != end) return;
        sensexNotified = end;
        sensexReady.Writer.TryWrite(true);
    }

    private static Bar? Closed(Bar? native, StreamMinuteWindow window, DateTimeOffset now)
    {
        var end = NiftyClosedMinuteRefresh.CloseAt(now);
        if (now - end > SensexMinuteCache.Deadline) return null;
        return VerifiedClose(native, window, end, now);
    }

    private static Bar? VerifiedClose(Bar? native, StreamMinuteWindow window, DateTimeOffset end, DateTimeOffset now)
    {
        if (native?.Start == end.AddMinutes(-1))
        {
            if (native.Conflict) return null;
            if (native.Confirmed) return native;
        }
        return window.Read(end, now);
    }

    // Read only: never drain a regular entry notification or require futures for a cash trigger.
    // The close must have qualified on receipt. Hero Zero has its own 30-second decision deadline.
    internal Candle? ExpiryClose(Guid id, bool sensex, DateTimeOffset end)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (routing != null && routing.GetSource(sensex ? "SENSEX" : "NIFTY") != provider ||
                end != NiftyClosedMinuteRefresh.CloseAt(now) || now - end > TimeSpan.FromSeconds(30))
                return null;
            var bar = sensex ? VerifiedClose(sensexBar, sensexWindow, end, now)
                             : VerifiedClose(cashBar, indexWindow, end, now);
            return bar?.Start == end.AddMinutes(-1) ? bar.AsCandle(id, provider) : null;
        }
    }

    internal long? CompleteSensex(Guid id, List<Candle> rows, DateTimeOffset end)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (routing != null && routing.GetSource("SENSEX") != provider || rows.Count == 0 ||
                rows[^1].Source != provider || rows[^1].InstrumentId != id ||
                !rows[^1].IsValid || rows[^1].IntervalSeconds != 60 ||
                rows[^1].OpenTimeUtc != end.AddMinutes(-2) || now - end > SensexMinuteCache.Deadline ||
                Closed(sensexBar, sensexWindow, now) is not { } bar || bar.Start.AddMinutes(1) != end) return null;
            rows.Add(bar.AsCandle(id, provider));
            return sensexVersion;
        }
    }

    internal (decimal Close, long Generation)? Reference(DateTimeOffset end)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (routing != null && routing.Source != provider || end != NiftyClosedMinuteRefresh.CloseAt(now) ||
                Closed(cashBar, indexWindow, now) is not { } bar) return null;
            return (bar.Close, cashGeneration);
        }
    }

    internal bool CurrentReference(long version)
    {
        lock (sync) return cashGeneration == version;
    }

    internal bool CurrentSensex(long version)
    {
        lock (sync) return sensexVersion == version;
    }

    private bool ClosedPair(DateTimeOffset now) =>
        Closed(cashBar, indexWindow, now) != null && Closed(futureBar, futureWindow, now) != null;

    internal readonly MinuteReceipts Receipts = new();

    internal object DeliverySnapshot(DateTimeOffset end, NativeMinuteTimings? timings = null)
    {
        lock (sync)
            return new
            {
                end, pair = Trace(), cash = indexWindow.Summary(end), future = futureWindow.Summary(end),
                sensex = sensexWindow.Summary(end), priceAt = spot?.SourceTimestampUtc,
                niftyWoke = notified == end, sensexWoke = sensexNotified == end,
                niftyStored = storedClose == end, sensexSaved = sensexStored == end,
                primary = routing?.Source, secondary = routing?.GetSource("SENSEX"),
                readyNifty = routing?.IsReady("NIFTY", provider),
                readySensex = routing?.IsReady("SENSEX", provider),
                niftyProbe = routing?.LastProbe("NIFTY", provider),
                sensexProbe = routing?.LastProbe("SENSEX", provider),
                wires = Receipts.Take(), groww = primary?.DeliverySnapshot(end),
                futureRepair = proofEnd == end ? proofStatus : null,
                niftyHistory = timings?.Read("nifty", routing?.Source ?? "Groww", end),
                sensexHistory = timings?.Read("sensex", routing?.GetSource("SENSEX") ?? "Groww", end)
            };
    }

    internal string Trace()
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            string Kind(Bar? bar, StreamMinuteWindow window) => Closed(bar, window, now) is not { } selected
                ? "missing" : ReferenceEquals(selected, bar) ? "native" : "stream";
            return Kind(cashBar, indexWindow) + "/" + Kind(futureBar, futureWindow);
        }
    }
}
