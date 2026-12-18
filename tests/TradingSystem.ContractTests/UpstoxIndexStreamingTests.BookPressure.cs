using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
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
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future("sensex");
        var key = "BSE_FO|1234";
        var contracts = new Dictionary<string,FuturesDisplayContract>{ [key] = new("sensex",f.TradingSymbol) };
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
            UpstoxIndexStreamCodec.ObserveFutures(frame,published,contracts,cache);
        }
        if(scenario=="reconnect") cache.Reset("Upstox");
        clock.Now = At.AddMinutes(1).AddSeconds(scenario=="stale" ? 13 : 3);
        var result = cache.SupplyMissingFuture(scenario=="different" ? "OTHER" : f.TradingSymbol,At,history);
        Assert.Equal(accept ? 2 : 1,result.Candles.Count);
        Assert.Null(cache.AtClose("sensex",At.AddMinutes(1)));
        if(!accept) return;
        Assert.Equal(900,result.Candles[^1].Volume);
        Assert.Same(result,cache.SupplyMissingFuture(f.TradingSymbol,At,result));
    }

    [Theory]
    [InlineData("nifty", 2, true)]
    [InlineData("sensex", 2, true)]
    [InlineData("nifty", 3, false)]
    [InlineData("sensex", 3, false)]
    [InlineData("nifty", 2, false, "stale")]
    [InlineData("sensex", 2, false, "wrong")]
    [InlineData("sensex", 2, false, "size")]
    [InlineData("nifty", 2, false, "mismatch")]
    [InlineData("nifty", 2, false, "depth")]
    [InlineData("sensex", 2, false, "foreign")]
    public void ExistingFuturesReceiptsClassifyOnlyOneProvedLot(string market, int batch, bool ready, string fault = "")
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        for (int i = -12; i < 300; i++)
        {
            var now = clock.Now = At.AddSeconds(i);
            var count = 1000 + i / 2 * batch;
            if (i % 2 == 0)
            {
                // Three real scale matches. Then lose the Upstox stream.
                if (i < 0)
                    cache.Observe(market,f.TradingSymbol,"Upstox",now,now,fault == "mismatch" ? 99 : 101,
                        count*f.LotSize,f.LotSize,now,99,101);
                var receipt = new TradingSystem.Application.Broker.GrowwQuote(101,
                    now.AddSeconds(fault == "stale" ? -6 : 0).ToUnixTimeMilliseconds(),
                    101,90,103,10,count,null,null)
                {
                    Source = fault == "foreign" ? "Upstox" : "Groww",
                    LastTradeQuantity = fault == "size" && i > 0 ? 2*f.LotSize : f.LotSize
                };
                for (int copy = 0; copy < 2; copy++)
                    cache.ObserveReceipt(market,fault=="wrong" ? "OTHER" : f.TradingSymbol,f.LotSize,receipt,now);
            }
            if (i == 115) cache.Renew(market,f.TradingSymbol,"Groww",fault == "depth" ? "depth" : "price",now);
            cache.Observe(market,f.TradingSymbol,"Groww",now,null,null,null,null,now,99,101,
                bidSize: 500+i,askSize: 10);
        }
        var end = clock.Now = At.AddMinutes(5);
        var result = cache.Decision(market,end);
        Assert.Equal(ready,result.GrowwReady);
        Assert.False(result.UpstoxReady);
        if (!ready) return;
        Assert.Equal(30,result.Selected!.Samples);
        Assert.Equal(50,result.Selected.CoveragePercent);
        Assert.Equal(100,result.Selected.Buy);
        Assert.True(result.Selected.SingleLotEvidence);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void IndependentBooksRequireContinuityAndCannotSurviveConflictsOrWithdrawals(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        void Book(string broker, DateTimeOffset at, int bidSize, int askSize) =>
            cache.Observe(market, f.TradingSymbol, broker, at, null, null, null, null, at, 99, 101,
                bidSize: bidSize, askSize: askSize);
        for (var i = 0; i < 300; i++)
        {
            var at = clock.Now = At.AddSeconds(i);
            Book("Groww", at, 100+i, 100);
            Book("Upstox", at, 100, 100+i);
            if (i == 180) cache.Renew(market, f.TradingSymbol, "Groww","price",at);
        }
        var end = clock.Now = At.AddMinutes(5);
        Assert.Null(cache.BookAtClose(market,end));
        cache.Reset("Upstox",market);
        Assert.Equal("Groww", cache.BookAtClose(market,end)?.Provider);
        Assert.Null(cache.AtClose(market,end));
        cache.InvalidateGroww(market,"depth",end);
        Assert.Null(cache.BookReadings(market));
        for (int i = 0; i < 60; i++)
        {
            var at = clock.Now = end.AddSeconds(i);
            if (i < 15 || i >= 24) Book("Upstox",at,100+i,200);
            Book("Groww",at,200,100);
        }
        for (int burst = 1; burst < 400; burst++) Book("Groww",end.AddSeconds(59).AddMilliseconds(burst),200+burst,100);
        clock.Now = end.AddMinutes(1);
        Assert.Null(cache.BookReadings(market));
        for (int i = 0; i < 60; i++)
            Book("Upstox",clock.Now = end.AddSeconds(60+i),100+i,200);
        clock.Now = end.AddMinutes(2);
        Assert.Equal("Upstox",Assert.Single(cache.BookReadings(market)!).Provider);
        Book("Upstox",clock.Now,0,200);
        Assert.Null(cache.BookReadings(market));
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void DelayedIndependentDepthRecoversOnlyEarlierNativeBookBeforeClose(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        void Price(DateTimeOffset at, int total) =>
            cache.Observe(market, f.TradingSymbol, "Groww", at, at, 101, total, null, null, null, null, f.LotSize);
        void Book(DateTimeOffset at, DateTimeOffset seen, int bid) =>
            cache.Observe(market, f.TradingSymbol, "Groww", seen, null, null, null, null, at, bid, bid+2,
                bidSize: 100, askSize: 80);
        Price(At.AddSeconds(-3), 100);
        for (int i = 0; i < 100; i++)
        {
            var at = clock.Now = At.AddSeconds(i*3);
            Price(at, 101+i);
            Book(at.AddMilliseconds(-100), at.AddMilliseconds(50), 99);
            Book(at, at.AddMilliseconds(150), 101);
            Book(at, at.AddMilliseconds(200), 101);
        }
        var end = clock.Now = At.AddMinutes(5);
        var row = cache.AtClose(market,end);
        Assert.NotNull(row);
        Assert.Equal(20, row.Samples);
        Assert.Equal(20,cache.Inspect(market,"Groww",end).RecoveredBooks);
        Assert.Equal(100, row.Buy);
        Assert.Equal(100, row.CoveragePercent);
        Assert.True(row.QualifiedAt(end));
        Price(end,201);
        Book(end,end,99);
        Price(end.AddSeconds(3),202);
        Book(end.AddSeconds(2),end.AddSeconds(3),99);
        Book(end.AddSeconds(2.5),end.AddSeconds(3.1),100);
        Book(end.AddSeconds(3),end.AddSeconds(3.2),99);
        Price(end.AddSeconds(59),203);
        Book(end.AddSeconds(58.9),end.AddSeconds(59.1),99);
        Book(end.AddSeconds(59),end.AddMinutes(1),99);
        Assert.Equal(0,cache.Inspect(market,"Groww",end.AddMinutes(1)).Samples);
    }

    [Theory]
    [InlineData("nifty", 1)]
    [InlineData("nifty", 65)]
    [InlineData("sensex", 1)]
    [InlineData("sensex", 20)]
    [InlineData("nifty", 65, 1)]
    [InlineData("sensex", 20, 1)]
    [InlineData("nifty", 1, 1)]
    [InlineData("sensex", 1, 1)]
    public void IndependentlyProvedLotAndUnitCountersSurviveQuietReturn(string market, int growwStep, int peerStep = 0)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        var volume = 2501;
        if (peerStep == 0) peerStep = f.LotSize;
        var trade = At.AddSeconds(-5);
        for (int i = -5; i < 300; i++)
        {
            var now = clock.Now = At.AddSeconds(i);
            bool quiet = i % 60 is >= 10 and < 23;
            if (!quiet) { trade = now; volume++; }
            cache.Observe(market, f.TradingSymbol, "Upstox", now, trade, 99, volume * peerStep,
                peerStep, now, 99, 101, bidSize: 1000 + i, askSize: 100);
            WorkspaceFuturesStream.ObserveGroww(cache, f, "depth",
                new(now, null, null, null, 99, 1000 + i, 101, 100), now);
            if (!quiet) GrowwTick(cache, f, now, volume * growwStep, depth: false);
            if (i == 21) Assert.True(cache.QuietGroww(f, now));
        }
        var end = clock.Now = At.AddMinutes(5);
        var health = cache.Inspect(market, "Groww", end);
        Assert.Equal(growwStep == 1 ? "lots" : "units", health.CounterProof);
        Assert.Equal(47, health.Samples);
        Assert.True(cache.Decision(market, end).GrowwReady);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void TwoMatchesAndReplaysCannotProveLotScale(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        for (int i = 0; i < 20; i++)
        {
            var now = clock.Now = At.AddSeconds(i);
            var volume = 1000 + Math.Min(2,i);
            cache.Observe(market, f.TradingSymbol, "Upstox", now, At.AddSeconds(Math.Min(2,i)),
                i >= 2 ? 101 : 99, volume * f.LotSize, f.LotSize, now, 99, 101, bidSize: i + 1, askSize: 9);
            GrowwTick(cache, f, now, volume);
            WorkspaceFuturesStream.ObserveGroww(cache, f, "depth",
                new(now, null, null, null, 99, i + 1, 101, 100), now);
        }
        Assert.False(cache.QuietGroww(f, clock.Now));
        Assert.Equal("unconfirmed", cache.Inspect(market, "Groww", At.AddMinutes(1)).CounterProof);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void ActiveBooksWithBatchedVolumeHaveIndependentEvidenceNotFictitiousTrades(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var quotes = new WorkspaceIndexQuoteCache(clock, cache);
        var f = Future(market);
        for (var i = 0; i < 300; ++i)
        {
            var at = clock.Now = At.AddSeconds(i);
            cache.Observe(market, f.TradingSymbol, "Upstox", at, at, 101, (i+1)*50*f.LotSize,
                f.LotSize, at, 99, 101, bidSize: 1000+i, askSize: 500);
        }
        var end = clock.Now = At.AddMinutes(5);
        quotes.Observe(market, 101, "Groww", end, end);
        var reading = Assert.Single(quotes.Read(market)!.BookPressure!, p => p.Minutes == 5);
        Assert.Equal(299, reading.ChangedSeconds);
        Assert.Equal(100, reading.BidPercent);
        Assert.Equal(2, cache.Inspect(market, "Upstox", end).ClassifiedPercent);
        Assert.Equal(2, cache.Inspect(market, "Upstox", end).IdentifiedSizePercent);
        Assert.False(cache.Decision(market, end).UpstoxReady);
        clock.Now = end.AddSeconds(8);
        Assert.Null(cache.BookReadings(market));
    }
}
