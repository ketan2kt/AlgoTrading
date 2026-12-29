using System.Globalization;
using System.Threading.Channels;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// One consumer per entry lane. A lone price never constitutes a candle.
internal sealed partial class NiftyDecisionFeed(TimeProvider clock, PaperDataSource? routing = null)
{
    internal static readonly string CashKey = UpstoxReplayBackupCapture.IndexKey("NIFTY")!;
    private readonly Lock sync = new();
    private readonly string provider = "Upstox";
    private NiftyDecisionFeed? primary;
    private NiftyDecisionFeed(NiftyDecisionFeed owner, TimeProvider time, PaperDataSource? source) : this(time, source)
    {
        provider = "Groww";
        ready = owner.ready;
        sensexReady = owner.sensexReady;
    }

    // Only the notifications are shared. Each provider owns its own clocks,
    // OHLC, contract binding, cumulative volume, versions and disconnects.
    internal NiftyDecisionFeed For(string source)
    {
        if (source == provider) return this;
        ArgumentOutOfRangeException.ThrowIfNotEqual(source, "Groww", nameof(source));
        lock (sync) return primary ??= new(this, clock, routing);
    }
    private readonly Channel<bool> ready = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private Instrument? future;
    private string? futureKey;
    private Guid futureId;
    private Spot? spot;
    private TaskCompletionSource? nextSpot;
    private Bar? cashBar, futureBar;
    private DateTimeOffset notified, storedClose, waitingForSpot, waitingForPair;
    private string? storedProvider;
    private DateTimeOffset growwCash, growwFuture;
    private long generation, cashGeneration;

    internal sealed record Spot(DateTimeOffset SourceTimestampUtc, DateTimeOffset ReceivedAtUtc, decimal Price)
    {
        internal long? Version { get; init; }
    }
    internal sealed record Bar(DateTimeOffset Start, DateTimeOffset Published, decimal Open,
        decimal High, decimal Low, decimal Close, long Volume, bool Confirmed = false, bool Conflict = false)
    {
        internal bool Matches(Candle value, bool checkVolume) => value.IntervalSeconds == 60 &&
            value.OpenTimeUtc == Start && value.IsValid &&
            value.Open == Open && value.High == High && value.Low == Low && value.Close == Close &&
            (!checkVolume || value.Volume == Volume);

        internal Candle AsCandle(Guid id, string source) =>
            new(Guid.NewGuid(), id, Start, 60, Open, High, Low, Close, Volume, source);
    }

    internal void Track(Instrument? selected)
    {
        lock (sync)
        {
            if (future?.Id != selected?.Id || future?.ExchangeToken != selected?.ExchangeToken) ResetFuture();
            future = selected;
        }
    }

    internal string? Subscription(UpstoxPaperDataClient catalog)
    {
        Instrument? candidate;
        lock (sync) candidate = future;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromMinutes(330)).Date);
        if (candidate is not { IsActive: true, Exchange: "NSE", Type: InstrumentType.Future, LotSize: > 0 }
            || candidate.ExpiryDate is not { } date || date < today ||
            candidate.TradingSymbol != "NIFTY" + date.ToString("yyMMM", CultureInfo.InvariantCulture).ToUpperInvariant() + "FUT")
            return null;
        return catalog.CachedDerivativeKey(candidate);
    }

    internal void Bind(string? key)
    {
        lock (sync)
        {
            ResetCash();
            BindFuture(key);
        }
    }

    internal void BindFuture(string? key)
    {
        lock (sync)
        {
            ResetFuture();
            if (future is not null && key == "NSE_FO|" + future.ExchangeToken)
            {
                futureKey = key;
                futureId = future.Id;
            }
        }
    }

    internal void ResetCash()
    {
        lock (sync)
        {
            generation++;
            cashGeneration++;
            Receipts.Reset(CashKey);
            indexWindow.Reset();
            notified = default;
            waitingForPair = default;
            spot = null;
            nextSpot?.TrySetResult();
            cashBar = null;
        }
    }

    private void ResetFuture()
    {
        generation++;
        lastFutureTrade = null;
        Receipts.Reset("future");
        futureWindow.Reset();
        futureKey = null;
        futureId = Guid.Empty;
        notified = default;
        waitingForPair = default;
        futureBar = null;
    }

    internal bool Tracks(string key)
    {
        lock (sync) return key == CashKey || key == futureKey;
    }

    private static bool Usable(Spot? price, DateTimeOffset now) =>
        price != null && price.ReceivedAtUtc <= now && price.SourceTimestampUtc <= price.ReceivedAtUtc &&
        now - price.SourceTimestampUtc < TimeSpan.FromSeconds(1);

    internal void ObserveSpot(DateTimeOffset stamp, DateTimeOffset received, decimal price)
    {
        lock (sync)
        {
            var next = new Spot(stamp, received, price) { Version = generation };
            if (price <= 0 || !Usable(next, clock.GetUtcNow()) || spot?.SourceTimestampUtc >= stamp) return;
            spot = next;
            nextSpot?.TrySetResult();
            CheckReady();
        }
    }

    internal void ObserveBar(string key, DateTimeOffset start, DateTimeOffset published,
        decimal open, decimal high, decimal low, decimal close, long volume)
    {
        var now = clock.GetUtcNow();
        var end = start.AddMinutes(1);
        var local = start.ToOffset(TimeSpan.FromMinutes(330));
        if (published < end)
        {
            lock (sync)
                if (key == futureKey)
                    futureWindow.Reconcile(start, published, open, high, low, close, volume);
            return;
        }
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            local.TimeOfDay < new TimeSpan(9, 15, 0) || local.TimeOfDay >= new TimeSpan(15, 30, 0) ||
            start.Ticks % TimeSpan.TicksPerMinute != 0 || published > now ||
            now - published > TimeSpan.FromSeconds(4) || now - end > SensexMinuteCache.Deadline ||
            low <= 0 || low > Math.Min(open, close) || high < Math.Max(open, close) ||
            volume < 0 || key != CashKey && key != SensexKey && volume == 0) return;
        lock (sync)
        {
            if (key != CashKey && key != SensexKey && key != futureKey) return;
            ref var bar = ref (key == SensexKey ? ref sensexBar : ref (key == CashKey ? ref cashBar : ref futureBar));
            var next = new Bar(start, published, open, high, low, close, key == futureKey ? volume : 0);
            if (bar == null || start > bar.Start) bar = next;
            else if (bar.Start == start && !bar.Conflict)
            {
                if ((bar with { Published = published, Confirmed = false }) != next)
                {
                    bar = bar with { Conflict = true };
                    if (key == SensexKey) sensexVersion++;
                    else
                    {
                        generation++;
                        if (key == CashKey) cashGeneration++;
                    }
                }
                else if (published > bar.Published) bar = next with { Confirmed = true };
            }
            if (key == SensexKey) CheckSensex(now, end);
            else CheckReady();
        }
    }


    private void CheckReady()
    {
        var now = clock.GetUtcNow();
        var end = NiftyClosedMinuteRefresh.CloseAt(now);
        if (routing != null && routing.Source != provider && !routing.IsReady("NIFTY", provider) ||
            !Usable(spot, now) || spot!.SourceTimestampUtc < end) return;
        if (waitingForSpot == end)
        {
            waitingForSpot = default;
            ready.Writer.TryWrite(true);
        }
        if (notified >= end && waitingForPair != end) return;
        if (!ClosedPair(now) && !CanReadComplement(end, now)) return;
        waitingForPair = default;
        notified = end;
        ready.Writer.TryWrite(true);
    }

    internal Spot? ReadSpot(DateTimeOffset now, bool awaitRecovery = false)
    {
        lock (sync)
        {
            if (Usable(spot, now)) return spot;
            if (awaitRecovery) waitingForSpot = NiftyClosedMinuteRefresh.CloseAt(now);
            return null;
        }
    }

    // A one-second index stamp often expires just before the next packet arrives.
    // Only the flat entry lane may wait. Never let an idle poll hold the next
    // minute, substitute a different feed, or refresh a timestamp locally.
    internal async ValueTask<Spot?> RecoverSpotAsync(DateTimeOffset end, CancellationToken token)
    {
        TaskCompletionSource signal;
        TimeSpan budget;
        long version;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (NiftyClosedMinuteRefresh.CloseAt(now) != end) return null;
            if (Usable(spot, now)) return spot;
            var left = end.AddMinutes(1).AddMilliseconds(-50) - now;
            if (left <= TimeSpan.Zero || nextSpot != null)
            {
                waitingForSpot = end;
                return null;
            }
            budget = left < TimeSpan.FromMilliseconds(220) ? left : TimeSpan.FromMilliseconds(220);
            version = generation;
            signal = nextSpot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            try { await signal.Task.WaitAsync(budget, clock, token); }
            catch (TimeoutException) { /* Recheck under the lock before arming the next wake. */ }
            token.ThrowIfCancellationRequested();
            lock (sync)
            {
                var now = clock.GetUtcNow();
                if (NiftyClosedMinuteRefresh.CloseAt(now) != end) return null;
                if (version == generation && Usable(spot, now)) return spot;
                waitingForSpot = end;
                CheckReady();
                return null;
            }
        }
        finally { lock (sync) nextSpot = null; }
    }

    internal bool PairDelivered(DateTimeOffset end, DateTimeOffset now)
    {
        lock (sync)
            return storedClose == end && storedProvider == provider || HasStreamClose(false, end, now);
    }

    internal bool BackupReady(DateTimeOffset now)
    {
        lock (sync)
            return routing is { Source: "Groww" } && routing.IsReady("NIFTY", "Upstox") &&
                ClosedPair(now) && Usable(spot, now) && spot!.SourceTimestampUtc >= NiftyClosedMinuteRefresh.CloseAt(now);
    }

    // Overlay only a missing, fully closed pair in the current decision's detached
    // lists. Backfill remains authoritative and can never be overwritten here.
    internal long? Complete(Guid indexId, Guid selectedFuture, List<Candle> cash, List<Candle> futures)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (futureId != selectedFuture || futureKey == null) return null;
            var end = NiftyClosedMinuteRefresh.CloseAt(now);
            var streamedCash = Closed(cashBar, indexWindow, now);
            var streamedFuture = Closed(futureBar, futureWindow, now);
            if (now - end > SensexMinuteCache.Deadline || !Usable(spot, now) ||
                spot!.SourceTimestampUtc < end ||
                streamedCash == null && streamedFuture == null ||
                (streamedCash ?? CommittedBar(cash, indexId, end, cashBar, false)) is not { } index ||
                (streamedFuture ?? CommittedBar(futures, selectedFuture, end, futureBar, true)) is not { } contract)
            {
                // A late volume correction can invalidate a streamed pair
                // between the wake and this read. Allow exactly one new wake
                // on recovery; never loosen the checks or poll for missing data.
                if (notified == end) waitingForPair = end;
                return null;
            }
            waitingForPair = default;
            var latest = index.Start;
            bool Valid(List<Candle> rows, Guid id, Bar expected, bool volume) =>
                rows.Count > 0 && rows[^1].InstrumentId == id && rows[^1].Source == provider &&
                rows[^1].IntervalSeconds == 60 && rows[^1].IsValid &&
                (rows[^1].OpenTimeUtc == latest.AddMinutes(-1) || expected.Matches(rows[^1], volume));
            // Existing zero-volume placeholders are never actionable. A confirmed
            // same-provider close can supply volume only when all prices agree.
            bool repair = futures.Count > 0 && futures[^1].OpenTimeUtc == latest &&
                futures[^1].Volume == 0 && contract.Volume > 0;
            if (!Valid(cash, indexId, index, false) || !Valid(futures, selectedFuture, contract, !repair) ||
                !repair && cash[^1].OpenTimeUtc == latest && futures[^1].OpenTimeUtc == latest) return null;
            if (repair) futures[^1] = contract.AsCandle(selectedFuture, provider);
            if (cash[^1].OpenTimeUtc < latest) cash.Add(index.AsCandle(indexId, provider));
            if (futures[^1].OpenTimeUtc < latest) futures.Add(contract.AsCandle(selectedFuture, provider));
            return generation;
        }
    }

    internal bool Current(long version)
    {
        lock (sync) return generation == version;
    }

    internal void GrowwClosed(bool cash, DateTimeOffset close)
    {
        lock (sync)
        {
            if (close != NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow())) return;
            if (cash)
            {
                growwCash = close;
                PublishPeerCommit("Groww", close);
            }
            else growwFuture = close;
            if (growwCash == close && growwFuture == close) Stored("Groww", close);
        }
    }

    internal void Stored(string source, DateTimeOffset close)
    {
        lock (sync)
        {
            if (routing != null && routing.Source != source ||
                close != NiftyClosedMinuteRefresh.CloseAt(clock.GetUtcNow()) ||
                storedClose == close && storedProvider == source) return;
            storedClose = close;
            storedProvider = source;
            PublishPeerCommit(source, close);
            ready.Writer.TryWrite(true);
        }
    }

    internal ValueTask<bool> WaitAsync(CancellationToken token) => ready.Reader.ReadAsync(token);
}
