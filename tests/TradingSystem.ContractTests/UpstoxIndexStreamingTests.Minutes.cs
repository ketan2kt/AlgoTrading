using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void GrowwSensexReadyRequiresVerifiedCashEvenWhenFuturesFinishFirst(bool futureFirst, bool stored)
    {
        var clock = new Clock { Now = At.AddMilliseconds(120) };
        var times = new NativeMinuteTimings(clock);
        const string market = "sensex", provider = "Groww";
        void Future()
        {
            times.Record(market,provider,clock.Now,spot:false,saved:false);
            times.Record(market,provider,clock.Now,spot:false,saved:true,current:true);
        }
        void Spot()
        {
            if (stored) times.VerifiedStoredSpot(market,provider,clock.Now);
            else
            {
                times.Record(market,provider,clock.Now,spot:true,saved:false);
                times.Record(market,provider,clock.Now,spot:true,saved:true,current:true);
            }
        }
        times.Begin(market,provider,clock.Now);
        times.Requested(market,provider,clock.Now);
        times.RequestSpot(market,provider,clock.Now);
        if (futureFirst) Future(); else Spot();
        Assert.NotEqual("HistoryReadyWithinDeadline", times.Read(market,provider,At)!.Stage);
        if (futureFirst) Spot(); else Future();
        var saved = times.Read(market,provider,At)!;
        Assert.Equal("HistoryReadyWithinDeadline", saved.Stage);
        Assert.True(saved.First.CurrentSpot);
        Assert.Equal(!stored, saved.First.SpotReturnedMs.HasValue);
    }

    [Theory]
    [InlineData("Groww", "Upstox")]
    [InlineData("Upstox", "Groww")]
    public async Task SensexCommitWakesOnlyCurrentMinuteAndDoesNotMixContracts(string source, string other)
    {
        var clock = new Clock { Now = At.AddMilliseconds(400) };
        var feed = new NiftyDecisionFeed(clock);
        var id = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var wake = feed.WaitSensexAsync(deadline.Token);
        var duringWatch = feed.SensexFutureCommit(source, id, At);
        feed.SensexFutureStored(source, id, At.AddMinutes(-1));
        Assert.False(wake.IsCompleted);
        Assert.False(duringWatch.IsCompleted);
        feed.SensexFutureStored(source, id, At);
        Assert.True(await wake);
        Assert.True(await duringWatch.WaitAsync(deadline.Token));
        Assert.True(await feed.SensexFutureCommit(source, id, At).WaitAsync(deadline.Token));
        Assert.True(feed.HasSensexFuture(source, id, At));
        Assert.False(feed.HasSensexFuture(other, id, At));
        Assert.False(feed.HasSensexFuture(source, Guid.NewGuid(), At));
        var next = feed.WaitSensexAsync(deadline.Token);
        feed.SensexFutureStored(source, id, At);
        Assert.False(next.IsCompleted);
        clock.Now = At.AddMinutes(1);
        Assert.False(feed.HasSensexFuture(source, id, At));
        Assert.False(await feed.SensexFutureCommit(source, id, At).WaitAsync(deadline.Token));
        feed.SensexFutureStored(source, id, clock.Now);
        Assert.True(await next);
    }

    [Theory]
    [InlineData("fresh",true)]
    [InlineData("conflict",false)]
    [InlineData("stale",false)]
    [InlineData("different",false)]
    [InlineData("missingLow",false)]
    [InlineData("invalidLow",false)]
    [InlineData("wrongUnits",false)]
    [InlineData("duplicate",false)]
    [InlineData("forming",false)]
    [InlineData("groww",false)]
    [InlineData("reconnect",false)]
    public void ClosedSensexBarRequiresRepeatedNativePublicationAndMatchingPriorHistory(string scenario,bool accept)
    {
        var clock = new Clock();
        var cache = new SensexMinuteCache(clock);
        const string symbol = "SENSEX26DECFUT";
        cache.Reset(symbol);
        var key = "BSE_FO|1234";
        var contracts = new Dictionary<string,string>{ [key] = symbol };
        var prior = At.AddMinutes(-1);
        var stamp = prior.ToOffset(TimeSpan.FromHours(5.5)).ToString("yyyy-MM-dd'T'HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture);
        var history = new GrowwHistoricalCandles([new(stamp,99,101,98,100,scenario=="wrongUnits" ? 20 : 400,42)],100,1)
            { Source = scenario=="groww" ? "Groww" : "Upstox" };
        foreach(var start in new[] {prior,At})
        for(var i=1;i<=2;i++)
        {
            var current = start==At;
            var published = clock.Now = start.AddMinutes(1).AddSeconds(current && scenario=="forming"
                ? i-3 : current && scenario=="duplicate" ? 1 : i);
            var frame = LeaderFrame(key,start,current ? scenario=="conflict" && i==2 ? 901 : 900 : 400,
                published,close:100,low:current && scenario=="missingLow" ? null : current && scenario=="invalidLow" ? 101 : 98);
            UpstoxIndexStreamCodec.ObserveMinutes(frame,published,contracts,cache);
        }
        if(scenario=="reconnect") cache.Reset();
        clock.Now = At.AddMinutes(1).AddSeconds(scenario=="stale" ? 13 : 3);
        var result = cache.SupplyMissingFuture(scenario=="different" ? "OTHER" : symbol,At,history);
        Assert.Equal(accept ? 2 : 1,result.Candles.Count);
        if(!accept) return;
        Assert.Equal(900,result.Candles[^1].Volume);
        Assert.Same(result,cache.SupplyMissingFuture(symbol,At,result));
    }

    [Fact]
    public void SensexCloseDisplacesCachedResponseAndMissingMinuteGetsOneTimelyRetry()
    {
        var gate = new NiftyClosedMinuteRefresh(retrySeconds: 4);
        var empty = new GrowwHistoricalCandles([], null, 1);
        var last = new GrowwHistoricalCandle("2026-12-07T11:29:00", 100, 102, 99, 101, 80, null);
        var published = new GrowwHistoricalCandles([last], 101, 1);
        var forming = last with { SourceTimestamp = "2026-12-07T11:30:00", Close = 102 };
        var snapshot = UpstoxPaperDataClient.ClosedHistory(new([forming, last], 102, 1), At.AddSeconds(59));
        Assert.Equal(last, Assert.Single(snapshot.Candles));
        Assert.Equal(101, snapshot.ClosingPrice);
        var first = At.AddSeconds(1);
        Assert.False(gate.Begin(At, "Upstox"));
        Assert.True(gate.Begin(first, "Upstox"));
        Assert.True(UpstoxPaperDataClient.NeedsMinuteRefresh(At.AddSeconds(-1), empty, first, first));
        Assert.False(gate.Begin(At.AddSeconds(3), "Upstox"));
        var retry = At.AddSeconds(5);
        Assert.True(gate.Begin(retry, "Upstox"));
        Assert.True(UpstoxPaperDataClient.NeedsMinuteRefresh(first, empty, retry, retry));
        var lookupCompleted = first.AddMilliseconds(850);
        Assert.True(UpstoxPaperDataClient.NeedsMinuteRefresh(lookupCompleted,empty,retry,retry,first));
        Assert.False(UpstoxPaperDataClient.NeedsMinuteRefresh(lookupCompleted,published,retry,retry,first));
        Assert.False(UpstoxPaperDataClient.NeedsMinuteRefresh(lookupCompleted,empty,retry.AddTicks(-1),retry,first));
        Assert.False(UpstoxPaperDataClient.NeedsMinuteRefresh(retry,empty,retry,retry,retry));
        Assert.False(UpstoxPaperDataClient.NeedsMinuteRefresh(lookupCompleted,empty,retry,At.AddSeconds(12),first));
        Assert.False(UpstoxPaperDataClient.NeedsMinuteRefresh(first, published, retry, retry));
        Assert.False(gate.Begin(At.AddSeconds(10), "Upstox"));
        Assert.True(gate.Begin(At.AddSeconds(10), "Groww"));
    }

    [Theory]
    [InlineData("sensex", "Groww", 12000, 12000, "HistoryReadyWithinDeadline")]
    [InlineData("sensex", "Groww", 12001, 13000, "FuturesHistoryPendingAtDeadline")]
    [InlineData("nifty", "Upstox", 5900, 13000, "ImportPendingAtDeadline")]
    [InlineData("sensex", "Upstox", 8000, 9000, "HistoryReadyWithinDeadline")]
    public void LateScanSeparatesProviderFromImportAndPreservesRetry(
        string market, string provider, int arrival, int saved, string expected)
    {
        var clock = new Clock { Now = At.AddSeconds(1) };
        var times = new NativeMinuteTimings(clock);
        times.Begin(market,provider,clock.Now);
        times.Requested(market,provider,clock.Now);
        times.Record(market,provider,clock.Now,false,false);
        times.Record(market,provider,clock.Now,false,true,current:false);
        var first = times.Read(market,provider,At);
        Assert.Equal("LatestFuturesBarMissing", first?.Stage);
        clock.Now = At.AddSeconds(5);
        times.Begin(market,provider,clock.Now);
        times.Requested(market,provider,clock.Now);
        if (provider == "Upstox") times.Record(market,provider,clock.Now,true,false);
        clock.Now = At.AddMilliseconds(arrival);
        times.Record(market,provider,clock.Now,false,false);
        clock.Now = At.AddMilliseconds(saved);
        times.Record(market,provider,clock.Now,false,true,current:true);
        if (provider == "Upstox") times.Record(market,provider,clock.Now,true,true,current:true);
        var trace = times.Read(market,provider,At);
        Assert.NotNull(trace);
        Assert.Equal(first?.First,trace.First);
        Assert.Equal(expected,trace.Stage);
        Assert.Null(times.Read(market,provider,At.AddMinutes(1)));
        Assert.Null(times.Read(market == "sensex" ? "nifty" : "sensex",provider,At));
        Assert.Null(times.Read(market,provider == "Groww" ? "Upstox" : "Groww", At));
    }

    [Theory]
    [InlineData("nifty","Upstox","Groww")]
    [InlineData("sensex","Groww","Upstox")]
    public void LateRouteChangeIsNotReportedAsTheWorkerSleeping(string market,string active,string earlier)
    {
        var clock = new Clock { Now = At.AddMilliseconds(1408) };
        var times = new NativeMinuteTimings(clock);
        times.Begin(market,earlier,clock.Now);
        times.Requested(market,earlier,clock.Now);
        times.Record(market,earlier,clock.Now,false,false,mismatch:true);
        clock.Now = At.AddMilliseconds(22408);
        times.Begin(market,active,clock.Now);
        var trace = times.Read(market,active,At);
        Assert.NotNull(trace);
        Assert.Equal("LateProviderSwitch", trace.Stage);
        times.Begin(market,earlier,clock.Now);
        Assert.Equal("ProviderChanged",times.Read(market,earlier,At)?.Stage);
        clock.Now = clock.Now.AddMinutes(1);
        times.Begin(market,active,clock.Now);
        var next = times.Read(market,active,At.AddMinutes(1));
        Assert.Equal("LateWorkerStart",next?.Stage);
        Assert.Null(next?.OtherProvider);
    }

    [Theory]
    [InlineData("nifty", "InstrumentLookupTimeout")]
    [InlineData("sensex", "MissingFuturesInstrument")]
    [InlineData("nifty", "FuturesHistoryFailed")]
    public void EarlyFailureAndMissingEvidenceAreNotReportedAsBrokerLatency(string market, string failure)
    {
        var clock = new Clock { Now = At.AddSeconds(1) };
        var times = new NativeMinuteTimings(clock);
        times.Begin(market, "Groww", clock.Now);
        if (failure == "FuturesHistoryFailed") times.Requested(market, "Groww", clock.Now);
        clock.Now = At.AddSeconds(3);
        times.Failed(market, "Groww", clock.Now, failure);
        times.Failed(market, "Groww", clock.Now, "HistoryImportFailed");
        var first = times.Read(market, "Groww", At)!;
        Assert.Equal(failure, first.Stage);
        if (failure != "FuturesHistoryFailed") Assert.Null(first.First.RequestedMs);
        clock.Now = At.AddSeconds(6);
        times.Begin(market, "Groww", clock.Now);
        times.Requested(market, "Groww", clock.Now);
        times.Record(market, "Groww", clock.Now, false, false);
        times.Record(market, "Groww", clock.Now, false, true, current: true);
        var trace = times.Read(market, "Groww", At)!;
        Assert.Equal("HistoryReadyWithinDeadline", trace.Stage);
    }
}
