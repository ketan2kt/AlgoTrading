using System.Text;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    private const string FutureKey = "NSE_FO|8321";

    [Fact]
    public async Task NiftySpotGapDoesNotBorrowOldPricesOrMissTheNextWake()
    {
        var clock = new FastClock { Now = At.AddMilliseconds(1075) };
        var feed = new NiftyDecisionFeed(clock);
        Assert.Null(await feed.RecoverSpotAsync(At, default));
        Assert.Equal(TimeSpan.FromMilliseconds(220), Assert.Single(clock.Delays));
        var wake = feed.WaitAsync(default).AsTask();
        feed.ObserveSpot(At, clock.Now, 103);
        Assert.False(wake.IsCompleted);
        feed.ObserveSpot(clock.Now, clock.Now, 104);
        Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(2)));
        clock.Now = At.AddMilliseconds(59990);
        Assert.Null(await feed.RecoverSpotAsync(At, default));
        Assert.Single(clock.Delays);
    }

    [Fact]
    public async Task SpotWaitCannotBridgeADisconnectOrHoldTheLaneOnCancellation()
    {
        var clock = new Clock { Now = At.AddMilliseconds(70) };
        var feed = new NiftyDecisionFeed(clock);
        var wait = feed.RecoverSpotAsync(At, default).AsTask();
        feed.ResetCash();
        Assert.Null(await wait);
        using var stop = new CancellationTokenSource();
        var second = feed.RecoverSpotAsync(At, stop.Token).AsTask();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        feed.ObserveSpot(clock.Now, clock.Now, 117);
        Assert.Equal(117, (await feed.RecoverSpotAsync(At, default))!.Price);
    }

    [Theory]
    [InlineData("Groww", 2654)]
    [InlineData("Upstox", 9060)]
    [InlineData("Upstox", 1058)]
    [InlineData("Upstox", 50048)]
    [InlineData("Upstox", 1075)]
    public async Task NiftyStalePollRecoversOnlyOnANewSameProviderTick(string source, int offset)
    {
        var clock = new Clock { Now = At.AddMilliseconds(offset) };
        var root = new NiftyDecisionFeed(clock);
        var feed = root.For(source);
        var prior = clock.Now.AddMilliseconds(-offset % 1000 - 1000);
        feed.ObserveSpot(prior, clock.Now, 101);
        var read = feed.RecoverSpotAsync(At, default).AsTask();
        root.For(source == "Groww" ? "Upstox" : "Groww").ObserveSpot(clock.Now, clock.Now, 103);
        feed.ObserveSpot(clock.Now.AddSeconds(-1), clock.Now, 102);
        Assert.False(read.IsCompleted);
        clock.Now = clock.Now.AddMilliseconds(55);
        feed.ObserveSpot(clock.Now.AddMilliseconds(-12), clock.Now, 104);
        var tick = await read;
        Assert.Equal(104, tick!.Price);
        Assert.Equal(clock.Now.AddMilliseconds(-12), tick.SourceTimestampUtc);
        Assert.True(feed.Current(tick.Version!.Value));
    }

    [Fact]
    public void NiftyIdlePollCannotSleepPastTheOpen()
    {
        var open = new DateTimeOffset(2026, 12, 29, 3, 45, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromSeconds(2), GrowwNiftyLiveMarketDataService.ClosedPollDelay(open.AddSeconds(-2)));
        Assert.Equal(TimeSpan.Zero, GrowwNiftyLiveMarketDataService.ClosedPollDelay(open));
        Assert.Equal(TimeSpan.FromSeconds(30), GrowwNiftyLiveMarketDataService.ClosedPollDelay(open.AddSeconds(-45)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NiftyDecisionFeedWakesOnSecondGrowwCommitRegardlessOfOrder(bool cashFirst)
    {
        var clock = new Clock { Now = At.AddMilliseconds(255) };
        var feed = new NiftyDecisionFeed(clock);
        // Inspect the pending channel read itself. AsTask() would also time
        // an unrelated thread-pool continuation on a busy CI runner.
        var wait = feed.WaitAsync(default);
        feed.GrowwClosed(cashFirst, At);
        feed.GrowwClosed(!cashFirst, At.AddMinutes(-1));
        Assert.False(wait.IsCompleted);
        feed.GrowwClosed(!cashFirst, At);
        Assert.True(wait.IsCompletedSuccessfully);
        Assert.True(await wait);
        var normal = TimeSpan.FromSeconds(2);
        Assert.Equal(TimeSpan.FromMilliseconds(525), NiftyClosedMinuteRefresh.AlignQuoteDelay(At.AddMilliseconds(-500), normal));
        Assert.Equal(normal, NiftyClosedMinuteRefresh.AlignQuoteDelay(At, normal));
    }

    private static void DoubleField(Stream stream, int field, double value)
    {
        stream.WriteByte((byte)(field * 8 + 1));
        stream.Write(BitConverter.GetBytes(value));
    }

    private static (NiftyDecisionFeed Feed, Instrument Future) NiftyFixture(Clock clock)
    {
        var feed = new NiftyDecisionFeed(clock);
        var contract = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26DECFUT",
            InstrumentSegment.FuturesAndOptions, InstrumentType.Future, At);
        contract.UpdateBrokerMetadata("8321", "NSE-NIFTY26DECFUT", new(2026,12,29), null, 65, 5);
        feed.Track(contract);
        feed.Bind(FutureKey);
        return (feed, contract);
    }

    private static byte[] NiftyFrame(bool cash, DateTimeOffset start, DateTimeOffset published,
        double close = 100, int type = 1, int volume = 600, string? key = null, long? cumulative = null)
    {
        using var data = new MemoryStream();
        V(data,8); V(data,(ulong)type);
        using var ltpc = new MemoryStream();
        DoubleField(ltpc,1,102.25);
        if (cumulative.HasValue)
        {
            V(ltpc,16); V(ltpc,(ulong)published.ToUnixTimeMilliseconds());
        }
        using var row = new MemoryStream();
        B(row,1,"I1"u8.ToArray());
        DoubleField(row,2,99); DoubleField(row,3,102); DoubleField(row,4,98); DoubleField(row,5,close);
        V(row,48); V(row,(ulong)volume); V(row,56); V(row,(ulong)start.ToUnixTimeMilliseconds());
        using var bars = new MemoryStream();
        B(bars,1,row.ToArray());
        using var market = new MemoryStream();
        B(market,1,ltpc.ToArray()); B(market,cash ? 2 : 4,bars.ToArray());
        if (cumulative.HasValue) { V(market,48); V(market,(ulong)cumulative.Value); }
        using var full = new MemoryStream();
        B(full,cash ? 2 : 1,market.ToArray());
        using var feed = new MemoryStream();
        B(feed,2,full.ToArray());
        using var entry = new MemoryStream();
        B(entry,1,Encoding.UTF8.GetBytes(key ?? (cash ? NiftyDecisionFeed.CashKey : FutureKey)));
        B(entry,2,feed.ToArray()); B(data,2,entry.ToArray());
        V(data,24); V(data,(ulong)published.ToUnixTimeMilliseconds());
        return data.ToArray();
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("missingFuture")]
    [InlineData("wrongKey")]
    [InlineData("badVolume")]
    [InlineData("forming")]
    [InlineData("snapshot")]
    [InlineData("stale")]
    [InlineData("duplicate")]
    [InlineData("conflict")]
    [InlineData("reconnect")]
    [InlineData("historicalGap")]
    [InlineData("providerMismatch")]
    [InlineData("existingConflict")]
    public async Task NiftyDecisionFeedAcceptsOnlyMatchedClosedMinutes(string test)
    {
        var clock = new Clock { Now = At };
        var (feed, future) = NiftyFixture(clock);
        var indexId = Guid.NewGuid();
        var start = At.AddMinutes(-1);
        using var cancellation = new CancellationTokenSource();
        var pending = feed.WaitAsync(cancellation.Token).AsTask();
        for (var i = 1; i <= 2; i++)
        {
            var published = At.AddMilliseconds(test == "duplicate" ? 50 : 90*i);
            clock.Now = published.AddMilliseconds(test == "stale" ? 1100 : 15);
            var frame = NiftyFrame(true, test == "forming" ? At : start, published,
                test == "conflict" && i==2 ? 101 : 100, test=="snapshot" ? 0 : 1);
            Assert.Equal(102.25m, Assert.Single(UpstoxIndexStreamCodec.Decode(frame, clock.Now)).Price);
            UpstoxIndexStreamCodec.ObserveMinutes(frame,clock.Now,null,null,nifty:feed);
            if (test != "missingFuture")
                UpstoxIndexStreamCodec.ObserveMinutes(NiftyFrame(false,start,published,
                    volume: test=="badVolume" ? 0 : 600, key:test=="wrongKey" ? "NSE_FO|123" : null),
                    clock.Now,null,null,nifty:feed);
            if (i == 1)
            {
                Assert.False(pending.IsCompleted);
                if (test == "reconnect") feed.Bind(FutureKey);
            }
        }
        var source = test == "providerMismatch" ? "Groww" : "Upstox";
        List<Candle> cash = [new(Guid.NewGuid(),indexId,start.AddMinutes(test=="historicalGap"?-2:-1),
            60, 99,102,98,100,0,source)];
        List<Candle> futures = [new(Guid.NewGuid(),future.Id,start.AddMinutes(-1),60,99,102,98,100,650,"Upstox")];
        if (test=="existingConflict") cash.Add(new(Guid.NewGuid(),indexId,start,60,99,102,98,101,0,"Upstox"));
        var version = feed.Complete(indexId, future.Id, cash, futures);
        if (test != "healthy")
        {
            Assert.Null(version);
            Assert.Single(futures);
            if (test is not ("historicalGap" or "providerMismatch" or "existingConflict"))
                Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            return;
        }
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(version.HasValue);
        Assert.Equal(195, (clock.Now - At).TotalMilliseconds);
        Assert.Equal(102.25m, feed.ReadSpot(clock.Now)?.Price);
        Assert.Null(feed.ReadSpot(At.AddMilliseconds(1180)));
        Assert.Equal(start,cash[^1].OpenTimeUtc);
        Assert.Equal(100,cash[^1].Close);
        Assert.Equal(600,futures[^1].Volume);
        Assert.Null(feed.Complete(indexId, future.Id, cash, futures));
        Assert.True(feed.Current(version.Value));
        var quoteVersion = feed.ReadSpot(clock.Now)!.Version;
        Assert.Equal(version, quoteVersion);
        feed.Bind(null);
        Assert.False(feed.Current(version.Value));
        Assert.False(feed.Current(quoteVersion!.Value));
        Assert.Null(feed.ReadSpot(clock.Now));
    }

    [Fact]
    public async Task NiftyDecisionFeedRestartsOnlyOnNewDataAndCoalescesWakeups()
    {
        var clock = new Clock { Now = At.AddMilliseconds(120) };
        var (feed, _) = NiftyFixture(clock);
        using var stop = new CancellationTokenSource();
        var wait = feed.WaitAsync(stop.Token).AsTask();
        Assert.Null(feed.ReadSpot(clock.Now, true));
        feed.ObserveSpot(At.AddSeconds(-2),clock.Now,100);
        Assert.False(wait.IsCompleted);
        feed.ObserveSpot(At.AddMilliseconds(119),clock.Now,101);
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(2)));
        feed.Stored("Groww",At);
        Assert.True(await feed.WaitAsync(stop.Token));
        feed.Stored("Groww",At);
        feed.Stored("Upstox",At.AddMinutes(-1));
        var next = feed.WaitAsync(stop.Token).AsTask();
        Assert.False(next.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }
}
