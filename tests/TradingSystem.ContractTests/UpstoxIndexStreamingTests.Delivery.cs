using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    private sealed class PublicationClock : Clock
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromMilliseconds(37)) Now += dueTime;
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task SlightClockLeadReachesBothIndexWatchdogsAtOriginalTimestamp()
    {
        var clock = new PublicationClock();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = new Socket();
        var stamp = At.AddMilliseconds(37);
        socket.Enqueue(Frame(stamp, All(stamp.ToUnixTimeMilliseconds())), true);
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), new Sockets(socket), clock);
        var markets = new HashSet<string>();
        await transport.ConsumeAsync("test-only", quote =>
        {
            Assert.Equal(stamp,quote.SourceAtUtc);
            Assert.True(clock.Now >= stamp);
            markets.Add(quote.Market);
            if (markets.Count == 2) stop.Cancel();
        }, stop.Token);
        Assert.True(markets.SetEquals(["nifty","sensex"]));
        Assert.Single(socket.Sent);
    }

    private static readonly int[] HandoffDelays = [200, 300, 500, 1000];
    [Theory]
    [InlineData(2, true)]
    [InlineData(31, false)]
    public async Task RollingHandoffCannotStartOnAnotherOwnersLease(int conflicts, bool expected)
    {
        var clock = new FastClock();
        int calls = 0;
        var acquired = await LivePriceStreamLease.AcquireDuringHandoffAsync(_ =>
        {
            if (++calls <= conflicts)
                throw new Azure.RequestFailedException(409,"busy","LeaseAlreadyPresent",null);
            return Task.CompletedTask;
        }, clock, default);
        Assert.Equal(expected,acquired);
        Assert.Equal(Math.Min(31,conflicts+1),calls);
        Assert.Equal(HandoffDelays.Take(Math.Min(4, conflicts)),
            clock.Delays.Take(4).Select(d => (int)d.TotalMilliseconds));
        Assert.All(clock.Delays.Skip(4), d => Assert.Equal(TimeSpan.FromSeconds(2), d));
        await Assert.ThrowsAsync<Azure.RequestFailedException>(() =>
            LivePriceStreamLease.AcquireDuringHandoffAsync(_ => throw new Azure.RequestFailedException(403,"denied"),
                clock,default));
    }

    [Theory]
    [InlineData(0, 1000, true)]
    [InlineData(915, 1000, true)]
    [InlineData(1000, 1000, false)]
    [InlineData(2000, 3250, true)]
    [InlineData(3250, 3250, false)]
    [InlineData(57600, 3250, false)]
    public void RestartRejoinsOnlyUnexpiredBoundaryOnce(int milliseconds, int limit, bool current)
    {
        var now = At.AddMilliseconds(milliseconds);
        var initial = GrowwSensexFuturesMarketDataService.NextBoundary(now, default, limit);
        Assert.Equal(current ? At : At.AddMinutes(1), initial);
        Assert.Equal(initial.AddMinutes(1),
            GrowwSensexFuturesMarketDataService.NextBoundary(initial.AddMilliseconds(200), initial, limit));
    }

    [Fact]
    public void ResettingOnlyFuturePreservesSensexPeerAndFreshSpot()
    {
        var clock = new Clock { Now = At.AddMilliseconds(400) };
        var (feed,_) = NiftyFixture(clock);
        for (int j=0; j<60; j++)
        {
            var stamp = At.AddMinutes(-1).AddSeconds(j);
            feed.Print(NiftyDecisionFeed.CashKey, stamp, stamp, 101, null);
            if (j == 51) feed.BindFuture(FutureKey);
        }
        feed.ObserveSpot(At, clock.Now, 102);
        var peer = feed.Reference(At)!.Value;
        var spot = feed.ReadSpot(clock.Now)!;
        feed.BindFuture(null);
        Assert.True(feed.CurrentReference(peer.Generation));
        Assert.False(feed.Current(spot.Version!.Value));
        Assert.Equal(101,feed.Reference(At)!.Value.Close);
        Assert.Equal(102,feed.ReadSpot(clock.Now)!.Price);
        feed.ResetCash();
        Assert.False(feed.CurrentReference(peer.Generation));
        Assert.Null(feed.Reference(At));
        Assert.Null(feed.ReadSpot(clock.Now));
    }

    [Fact]
    public async Task UpstoxCashCommitReleasesPeerWithoutWaitingForNiftyFuture()
    {
        var clock = new Clock { Now = At.AddMilliseconds(80) };
        var feed = new NiftyDecisionFeed(clock);
        using var cancel = new CancellationTokenSource();
        var pair = feed.WaitAsync(cancel.Token).AsTask();
        var reference = feed.PeerCommit("Upstox", At);
        feed.CashCommitted("Groww", At);
        feed.CashCommitted("Upstox", At.AddMinutes(-1));
        Assert.False(reference.IsCompleted);
        feed.CashCommitted("Upstox", At);
        Assert.True(await reference.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(await feed.PeerCommit("Upstox", At));
        Assert.False(pair.IsCompleted);
        feed.Stored("Upstox",At);
        Assert.True(await pair.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void EarlierRetryIsBoundedAndPreservesLateRecovery()
    {
        var gate = new NiftyClosedMinuteRefresh(4,50);
        var first = At.AddMilliseconds(60);
        var retry = At.AddMilliseconds(440);
        Assert.True(gate.Begin(first,"Upstox"));
        Assert.False(gate.Begin(At.AddMilliseconds(399),"Upstox",true));
        Assert.False(gate.Begin(retry,"Upstox"));
        Assert.True(gate.Begin(retry,"Upstox",true));
        Assert.False(gate.Begin(At.AddMilliseconds(600),"Upstox",true));
        Assert.True(gate.Begin(first.AddSeconds(4),"Upstox"));
        Assert.False(gate.Begin(first.AddSeconds(9),"Upstox",true));
        var empty = new GrowwHistoricalCandles([],null,1);
        Assert.True(UpstoxPaperDataClient.NeedsMinuteRefresh(first,empty,retry,retry,first,true));
        Assert.False(UpstoxPaperDataClient.NeedsMinuteRefresh(first,empty,retry,retry,first,false));
        Assert.False(UpstoxPaperDataClient.NeedsMinuteRefresh(retry,empty,retry,retry,retry,true));
    }

    [Fact]
    public void ReceivedFramesRemainMeasurableAfterRejectionAndReconnect()
    {
        var clock = new Clock { Now = At };
        var (feed,_) = NiftyFixture(clock);
        feed.Receipts.Take();
        foreach (var delta in new[]{-5100,100})
        {
            var frame = NiftyFrame(true,At.AddMinutes(-1),At.AddMilliseconds(delta),key:NiftyDecisionFeed.SensexKey);
            UpstoxIndexStreamCodec.ObserveMinutes(frame,At,null,null,nifty:feed);
        }
        feed.ResetSensex();
        var counts = feed.Receipts.Take();
        Assert.Equal(new MinuteReceipts.Counts(2,1,1,1,1,MaxLeadMs:100),counts.Sensex);
        Assert.Equal(0,counts.Nifty.Received);
        Assert.Equal(0,feed.Receipts.Take().Sensex.Received);
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    [InlineData(3600000, false)]
    public async Task WaitForBrokerTimeOnlyWithinBound(int lead, bool usable)
    {
        var clock = new FastClock();
        var (feed, _) = NiftyFixture(clock);
        foreach (var key in new[]{NiftyDecisionFeed.CashKey, NiftyDecisionFeed.SensexKey, FutureKey})
        {
            var arrival = clock.Now;
            var stamp = arrival.AddMilliseconds(lead);
            var frame = NiftyFrame(key != FutureKey, At.AddMinutes(-1), stamp, key:key, cumulative:1000);
            var eligible = await UpstoxIndexStreamCodec.WaitForPublicationAsync(frame, arrival, clock, default);
            Assert.Equal(usable ? stamp : arrival, eligible);
            UpstoxIndexStreamCodec.ObserveMinutes(frame, eligible, null, null, nifty:feed, socketArrival:arrival);
        }
        Assert.Equal(usable ? 3 : 0, clock.Delays.Count);
        Assert.Equal(usable, feed.ReadSpot(clock.Now) is not null);
        var snapshot = feed.Receipts.Take();
        foreach (var row in new[]{snapshot.Nifty, snapshot.Future, snapshot.Sensex})
        {
            Assert.Equal(1,row.Ahead);
            Assert.Equal(lead,row.MaxLeadMs);
            Assert.Equal(usable ? 1 : 0,row.Recovered);
        }
    }

    [Fact]
    public async Task UnadvancedClockAndCancelledStreamNeverAcceptEarlyQuote()
    {
        var clock = new Clock();
        var (feed, _) = NiftyFixture(clock);
        var frame = NiftyFrame(true, At.AddMinutes(-1), At.AddMilliseconds(15));
        var now = await UpstoxIndexStreamCodec.WaitForPublicationAsync(frame, At, clock, default);
        UpstoxIndexStreamCodec.ObserveMinutes(frame, now, null, null, nifty:feed, socketArrival:At);
        Assert.Null(feed.ReadSpot(now));
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await UpstoxIndexStreamCodec.WaitForPublicationAsync(frame, At, clock, stopped.Token));
    }

    [Theory]
    [InlineData("both")]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("wrongRoute")]
    [InlineData("disconnected")]
    public async Task GrowwDecisionPricesStayIsolated(string scenario)
    {
        var clock = new Clock { Now = At.AddMinutes(-1) };
        var (root, future) = NiftyFixture(clock);
        var feed = root.For("Groww");
        var start = At.AddMinutes(-1);
        var n = new Instrument(Guid.NewGuid(),"NSE","NIFTY",InstrumentSegment.Cash,InstrumentType.Index,start);
        var s = new Instrument(Guid.NewGuid(),"BSE","SENSEX",InstrumentSegment.Cash,InstrumentType.Index,start);
        n.UpdateIndexBrokerMetadata("101","NSE-NIFTY");
        s.UpdateIndexBrokerMetadata("102","BSE-SENSEX");
        var topics = GrowwDecisionStream.Select([n,s,future],DateOnly.FromDateTime(At.Date));
        Assert.Equal(3,topics.Length);
        feed.Track(future);
        feed.Bind(FutureKey);
        var wake = root.WaitAsync(default).AsTask();
        var peer = root.WaitSensexAsync(default).AsTask();
        for(var j=-1;j<60;j++)
        {
            var t = start.AddSeconds(j);
            clock.Now = t.AddMilliseconds(45);
            if(scenario == "disconnected" && j == 44)
            {
                feed.Bind(FutureKey);
                feed.ResetSensex();
            }
            foreach(var i in topics)
            {
                var contract = i.Type == InstrumentType.Future;
                var stale = scenario == "stale" && j>=54;
                var accept = GrowwDecisionStream.Observe(feed,i,contract?"price":"index",
                    new(stale?t.AddSeconds(-10):t,100+j,contract && scenario!="missing" ? 1001+j : null,
                        null,null,null,null,null),clock.Now);
                Assert.Equal(!stale && !(contract && scenario=="missing"),accept);
                if (scenario=="missing" && contract) root.Print(FutureKey,t,clock.Now,100+j,1001+j);
            }
        }
        clock.Now=At.AddMilliseconds(80);
        feed.Pulse();
        feed.ObserveSpot(At,clock.Now,160);
        List<Candle> Prior(Guid id) => [new(Guid.NewGuid(),id,start.AddMinutes(-1),60,100,104,99,101,
            10,scenario=="wrongRoute"?"Upstox":"Groww")];
        var cash=Prior(n.Id);
        var fut=Prior(future.Id);
        var sx=Prior(s.Id);
        var version=feed.Complete(n.Id,future.Id,cash,fut);
        var sv=feed.CompleteSensex(s.Id,sx,At);
        Assert.Equal(scenario=="both",version.HasValue);
        Assert.Equal(scenario is "both" or "missing",sv.HasValue);
        Assert.Null(root.Reference(At));
        if(scenario=="both")
        {
            Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.True(await peer.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(60,fut[^1].Volume);
            Assert.Equal(159,cash[^1].Close);
            Assert.Equal("Groww",sx[^1].Source);
            root.Bind(null);
            Assert.True(feed.Current(version!.Value));
            feed.Bind(null);
            Assert.False(feed.Current(version.Value));
        }
    }
}
