using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData("continuous")]
    [InlineData("missingVolume")]
    [InlineData("dropped")]
    [InlineData("lateStart")]
    [InlineData("reconnect")]
    [InlineData("snapshot")]
    [InlineData("regression")]
    public async Task NiftyDecisionFeedMinuteBoundaryBeforeHistory(string condition)
    {
        var clock = new Clock { Now = At.AddMinutes(-1) };
        var (feed, future) = NiftyFixture(clock);
        var start = At.AddMinutes(-1);
        using var cancel = new CancellationTokenSource();
        var cashWake = feed.WaitAsync(cancel.Token).AsTask();
        var sensexWake = feed.WaitSensexAsync(cancel.Token).AsTask();
        void Observe(byte[] data) => UpstoxIndexStreamCodec.ObserveMinutes(data, clock.Now, null, null, nifty: feed);
        for (int j = -1; j < 60; j++)
        {
            if (condition == "dropped" && j is >= 15 and < 25 ||
                condition == "lateStart" && j < 4) continue;
            if (condition == "reconnect" && j == 36)
            {
                feed.ResetSensex();
                feed.Bind(FutureKey);
            }
            var at = start.AddSeconds(j).AddMilliseconds(300);
            clock.Now = at.AddMilliseconds(25);
            var type = condition == "snapshot" ? 0 : 1;
            Observe(NiftyFrame(true, start, at, type:type));
            Observe(NiftyFrame(false, start, at, type:type, cumulative:condition == "missingVolume" ? null :
                condition == "regression" && j == 22 ? 10 : 1001 + j));
            Observe(Frame(at, [(NiftyDecisionFeed.SensexKey, 80000d + j, at.ToUnixTimeMilliseconds())], type));
        }
        Assert.False(cashWake.IsCompleted || sensexWake.IsCompleted);
        clock.Now = At.AddMilliseconds(80);
        feed.Pulse();
        Assert.False(cashWake.IsCompleted);
        Observe(NiftyFrame(true, At, At.AddMilliseconds(65)));
        var cashReady = condition is "continuous" or "missingVolume" or "regression";
        if (cashReady) Assert.True(await sensexWake.WaitAsync(TimeSpan.FromSeconds(2)));
        else Assert.False(sensexWake.IsCompleted);
        Assert.Equal(cashReady, feed.Reference(At).HasValue);
        Assert.Null(feed.Reference(start));
        if (condition == "continuous") Assert.True(await cashWake.WaitAsync(TimeSpan.FromSeconds(2)));
        else Assert.False(cashWake.IsCompleted);
        var id = Guid.NewGuid();
        List<Candle> History(Guid instrument) =>
            [new(Guid.NewGuid(), instrument, start.AddMinutes(-1), 60, 100, 110, 95, 100, 10, "Upstox")];
        var candles = History(id);
        var futures = History(future.Id);
        var sx = History(id);
        var version = feed.CompleteSensex(id, sx, At);
        Assert.Equal(cashReady, version.HasValue);
        if (version.HasValue)
        {
            Assert.Equal(80059m, sx[^1].Close);
            Assert.Null(feed.CompleteSensex(id, sx, At));
            feed.ResetSensex();
            Assert.False(feed.CurrentSensex(version.Value));
        }
        var nv = feed.Complete(id, future.Id, candles, futures);
        Assert.Equal(condition == "continuous", nv.HasValue);
        if (nv.HasValue)
        {
            Assert.True(await cashWake);
            Assert.Equal(60, futures[^1].Volume);
            Assert.Equal(102.25m, candles[^1].Close);
            Assert.Equal("stream/stream", feed.Trace());
            Assert.Null(feed.Complete(id, future.Id, candles, futures));
        }
        cancel.Cancel();
    }

    [Fact]
    public async Task RecoveredFuturesCloseRearmsConsumedNiftyWakeOnlyAfterVerifiedPair()
    {
        var start = At.AddMinutes(-1);
        var clock = new Clock { Now = start };
        var (feed, future) = NiftyFixture(clock);
        var cash = Guid.NewGuid();
        for (var i = -1; i < 60; i++)
        {
            var tick = start.AddSeconds(i).AddMilliseconds(100);
            clock.Now = tick;
            feed.Print(NiftyDecisionFeed.CashKey, tick, tick, 101, null);
            feed.Print(FutureKey, tick, tick, 102, 1001 + i);
        }
        clock.Now = At.AddMilliseconds(60);
        feed.ObserveSpot(At, clock.Now, 101);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.True(await feed.WaitAsync(deadline.Token));
        var wake = feed.WaitAsync(deadline.Token).AsTask();
        // The last trade belongs to the old minute, but the next published
        // cumulative total differs. The original streamed close is no longer usable.
        Assert.True(feed.PairDelivered(At, clock.Now));
        feed.Print(FutureKey, At.AddMilliseconds(-300), clock.Now, 102, 1061, clock.Now);
        Assert.False(feed.PairDelivered(At, clock.Now));
        List<Candle> Prior(Guid id) =>
            [new(Guid.NewGuid(), id, start.AddMinutes(-1), 60, 100, 110, 95, 100, 10, "Upstox")];
        var prices = Prior(cash);
        var volumes = Prior(future.Id);
        Assert.Null(feed.Complete(cash, future.Id, prices, volumes));
        Assert.Single(volumes);
        feed.Pulse();
        feed.ObserveBar(FutureKey, start, clock.Now, 102, 103, 101, 102, 61);
        Assert.False(wake.IsCompleted);
        clock.Now = At.AddMilliseconds(380);
        feed.ObserveBar(FutureKey, start, clock.Now, 102, 103, 101, 102, 61);
        Assert.True(await wake);
        Assert.True(feed.PairDelivered(At, clock.Now));
        Assert.NotNull(feed.Complete(cash, future.Id, prices, volumes));
        Assert.Equal(61, volumes[^1].Volume);
        feed.Pulse();
        var duplicate = feed.WaitAsync(deadline.Token).AsTask();
        Assert.False(duplicate.IsCompleted);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => duplicate);
    }

    [Fact]
    public async Task SensexFullFeedConfirmsNativeCloseIndependentlyOfNifty()
    {
        var clock = new Clock { Now = At.AddMilliseconds(300) };
        var (feed,_) = NiftyFixture(clock);
        var start = At.AddMinutes(-1);
        var id = Guid.NewGuid();
        List<Candle> rows = [new(Guid.NewGuid(),id,start.AddMinutes(-1),60,99,102,98,100,0,"Upstox")];
        var wait = feed.WaitSensexAsync(default).AsTask();
        void Publish(int ms, double price = 100)
        {
            var data = NiftyFrame(true,start,At.AddMilliseconds(ms),close:price,
                volume:0, key:NiftyDecisionFeed.SensexKey);
            Assert.Equal("sensex",Assert.Single(UpstoxIndexStreamCodec.Decode(data,clock.Now)).Market);
            UpstoxIndexStreamCodec.ObserveMinutes(data, clock.Now, null, null, nifty:feed);
        }
        Publish(20);
        Assert.False(wait.IsCompleted);
        Publish(80);
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Null(feed.ReadSpot(clock.Now));
        Assert.Null(feed.Reference(At));
        var version = feed.CompleteSensex(id,rows,At);
        Assert.True(version.HasValue);
        Assert.Equal(100m,rows[^1].Close);
        feed.ObserveSpot(At,clock.Now,25100m);
        var prior = feed.ReadSpot(clock.Now);
        Publish(100,101);
        Assert.False(feed.CurrentSensex(version.Value));
        feed.ResetSensex();
        Assert.Same(prior,feed.ReadSpot(clock.Now));
        Assert.True(feed.Tracks(FutureKey));
    }

    [Theory]
    [InlineData("unconfirmed",false)]
    [InlineData("wrongVolume",false)]
    [InlineData("wrongPrice",false)]
    [InlineData("regressed",false)]
    [InlineData("quiet",true)]
    [InlineData("matched",true)]
    public void NiftyDecisionFeedRequiresProofForFuturesGaps(string condition, bool expected)
    {
        var start = At.AddMinutes(-1);
        var window = new StreamMinuteWindow(true);
        for (var j=-1; j<60; j++)
        {
            if (j is >= 15 and <= 25) continue;
            var at = start.AddSeconds(j);
            var last = j == 26 && condition == "quiet" ? 14 : j;
            var total = j == 10 && condition == "regressed" ? 500 : 1001 + last;
            window.Add(at,at,101,total,start.AddSeconds(last));
            if (j == 26 && condition is not ("unconfirmed" or "quiet"))
                window.Reconcile(start,at,101,104,99,condition == "wrongPrice" ? 102 : 101,
                    condition == "wrongVolume" ? 28 : 27);
        }
        var bar = window.Read(At,At);
        Assert.Equal(expected, bar != null);
        if (bar != null) Assert.Equal(60,bar.Volume);
        if (condition == "matched") Assert.Equal(104,bar!.High);
    }

    [Fact]
    public async Task NiftyDecisionFeedPeerWakeIsSourceAndMinuteSpecificBeforeOrAfterCommit()
    {
        var clock = new Clock { Now = At.AddMilliseconds(805) };
        var feed = new NiftyDecisionFeed(clock);
        var wait = feed.PeerCommit("Groww", At);
        feed.GrowwClosed(false, At);
        feed.GrowwClosed(true, At.AddMinutes(-1));
        feed.Stored("Upstox", At);
        Assert.False(wait.IsCompleted);
        feed.GrowwClosed(true, At);
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(await feed.PeerCommit("Groww", At).WaitAsync(TimeSpan.FromSeconds(1)));
        var next = feed.PeerCommit("Groww", At.AddMinutes(1));
        Assert.False(next.IsCompleted);
        var changed = feed.PeerCommit("Upstox", At.AddMinutes(1));
        Assert.False(await next.WaitAsync(TimeSpan.FromSeconds(1)));
        clock.Now = At.AddMinutes(1);
        feed.Stored("Upstox", clock.Now);
        Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void NiftyDecisionFeedCumulativeBookKeepsQuietIntervalsWithoutInventingFills()
    {
        var window = new StreamMinuteWindow(true);
        var start = At.AddMinutes(-1);
        for (var j = 0; j < 60; j++)
        {
            var at = start.AddSeconds(j);
            var trade = j < 5 ? start.AddSeconds(-3) : start.AddSeconds(j < 45 ? 5 : 45);
            var price = j < 5 ? 250 : j < 45 ? 102 : 106;
            window.Add(at, at.AddMilliseconds(50), price, j < 5 ? 1000 : j < 45 ? 1065 : 1195, trade);
        }
        Assert.Null(window.Read(At, At.AddMilliseconds(-1)));
        var bar = Assert.IsType<NiftyDecisionFeed.Bar>(window.Read(At, At));
        Assert.Equal(195, bar.Volume);
        Assert.Equal(102, bar.Open);
        Assert.Equal(106, bar.High);
        Assert.Equal(106, bar.Close);
        // A late revision of the prior minute's cumulative total invalidates it.
        window.Add(At, At, 106, 1260, At.AddMilliseconds(-10));
        Assert.Null(window.Read(At, At));
    }

    [Fact]
    public void NiftyDecisionFeedSensexUsesLiveClosingBookButNotStaleMessages()
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var cache = new PeerTurnVolumeCache(clock);
        var trade = At.AddSeconds(-10);
        cache.Print(PeerTurnVolumeCache.Keys[0], trade, 100, trade);
        Assert.Equal(0,cache.Closes(At.AddMinutes(-16),16)["hdfcbank"][^1]);
        cache.Print(PeerTurnVolumeCache.Keys[0], trade, 100, At);
        Assert.Equal(100,cache.Closes(At.AddMinutes(-16),16)["hdfcbank"][^1]);
    }

    [Fact]
    public void NiftyDecisionFeedLeaderCloseNeverInventsVolumeOrLeaksNextMinute()
    {
        var clock = new Clock { Now = At.AddMilliseconds(-50) };
        var cache = new PeerTurnVolumeCache(clock);
        var key = PeerTurnVolumeCache.Keys[0];
        cache.Print(key, At.AddMilliseconds(-80), 101);
        Assert.Equal(0, cache.Closes(At.AddMinutes(-16),16)["hdfcbank"][^1]);
        clock.Now = At.AddMilliseconds(100);
        cache.Print(key, At.AddMilliseconds(50), 999);
        Assert.Equal(101, cache.Closes(At.AddMinutes(-16),16)["hdfcbank"][^1]);
        cache.ResetPrints();
        Assert.Equal(0, cache.Closes(At.AddMinutes(-16),16)["hdfcbank"][^1]);
    }
}
