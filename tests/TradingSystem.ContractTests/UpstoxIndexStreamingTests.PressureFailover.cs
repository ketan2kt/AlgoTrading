using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    private static HistoricalFeedInstrument Future(string market) => new(market,market=="sensex"?"BSE":"NSE",
        "FNO","123",market switch
        {
            "nifty" => "NIFTY26DECFUT", "bank-nifty" => "BANKNIFTY26DECFUT", _ => "SENSEX26DECFUT"
        },InstrumentType.Future,new(2026,12,29),null,market=="nifty"?65:market=="sensex"?20:30,.05m);

    private static void GrowwTick(WorkspaceFuturesPressureCache cache, HistoricalFeedInstrument future,
        DateTimeOffset at, decimal volume, int price = 99, bool depth = true)
    {
        if (depth)
            WorkspaceFuturesStream.ObserveGroww(cache, future, "depth", new(at,null,null,null,99,100,101,50),at);
        var point = new GrowwFeedPoint(at,price,volume,null,null,null,null,null);
        WorkspaceFuturesStream.ObserveGroww(cache, future, "price", point, at);
        WorkspaceFuturesStream.ObserveGroww(cache, future, "price", point, at); // duplicate
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("bank-nifty")]
    [InlineData("sensex")]
    public void QualifiedStandbyCoversDegradationAndDisconnectUntilCleanRecovery(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var future = Future(market);
        var key = future.Exchange + "_FO|123";
        var contracts = new Dictionary<string,FuturesDisplayContract> { [key] = new(market, future.TradingSymbol) };
        var volume = 2000;
        void Stream(int from, int until, int increment, bool groww = true)
        {
            for (var i = from; i < until; i++)
            {
                var at = clock.Now = At.AddSeconds(i);
                volume += increment;
                if (increment > 0)
                    UpstoxIndexStreamCodec.ObserveFutures(FullFrame(at, key, 101,
                        volume * future.LotSize, future.LotSize), at, contracts, cache);
                if (groww) GrowwTick(cache, future, at, i + 2000);
            }
        }
        PressureWindow Check(int second, string provider, bool primary, bool secondary)
        {
            var end = clock.Now = At.AddSeconds(second);
            var (window, up, gr) = cache.Decision(market, end);
            Assert.Equal(primary, up);
            Assert.Equal(secondary, gr);
            var frame = Assert.IsType<PressureWindow>(window);
            Assert.Equal(provider, frame.Provider);
            Assert.True(frame.QualifiedAt(end));
            Assert.Equal(provider=="Upstox" ? 100 : 0,frame.Buy);
            Assert.Equal(provider=="Upstox" ? 100 : 0,frame.FiveMinuteBuy);
            Assert.Equal(60,frame.Samples);
            return frame;
        }

        Stream(-1,300,1);
        Check(300,"Upstox",true,true);
        Stream(300,360,2); // 50% classified vs 100%: both pass
        Assert.Equal("Groww",cache.Read(market)![0].Provider);
        Check(360,"Groww",true,true);
        Stream(360,420,4); // alive but only 25% known
        Check(420,"Groww",false,true);
        cache.Reset("Upstox",market);
        Stream(420,480,0);
        Check(480,"Groww",false,true);
        Stream(480,720,1);
        Check(720,"Groww",false,true);
        Stream(720,780,1);
        Check(780,"Upstox",true,true);
        Stream(780,840,1,false);
        Check(840,"Upstox",true,false);
        clock.Now = At.AddSeconds(853);
        Assert.Null(cache.AtClose(market,At.AddSeconds(840)));
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("bank-nifty")]
    [InlineData("sensex")]
    public void BothWeakOrMismatchedContractsCannotSupplyPressure(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var future = Future(market);
        var volume = 2000;
        for (var i = -1; i < 300; i++)
        {
            var at = clock.Now = At.AddSeconds(i);
            volume += i % 2 == 0 ? 1 : 2;
            GrowwTick(cache,future,at,volume);
            cache.Observe(market,future.TradingSymbol,"Upstox",at,at,101,2000+i,null,at,99,101);
        }
        var end = clock.Now = At.AddMinutes(5);
        var decision = cache.Decision(market,end);
        Assert.False(decision.UpstoxReady);
        Assert.False(decision.GrowwReady);
        var frame = Assert.IsType<PressureWindow>(decision.Selected);
        Assert.Equal("Low",frame.Confidence);
        Assert.Equal(30,frame.Samples);
        Assert.Equal(33,frame.CoveragePercent);
        Assert.False(frame.QualifiedAt(end));
        cache.Observe(market,"DIFFERENT_EXPIRY","Upstox",end,end,101,3000,1,end,99,101);
        Assert.Null(cache.AtClose(market,end));
    }

    [Fact]
    public void DisconnectedMarketDoesNotInvalidateEitherFeedForItsPeers()
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        foreach (var market in ExpectedMarkets)
        {
            var future = Future(market);
            for (var i = -1; i < 300; i++)
            {
                var at = At.AddSeconds(i);
                GrowwTick(cache,future,at,2000+i);
                cache.Observe(market,future.TradingSymbol,"Upstox",at,at,101,2000+i,1,at,99,101);
            }
        }
        var end = clock.Now = At.AddMinutes(5);
        cache.Reset("Upstox","sensex");
        cache.Reset("Groww","bank-nifty");
        Assert.Equal("Groww",cache.AtClose("sensex",end)?.Provider);
        Assert.Equal("Upstox",cache.AtClose("bank-nifty",end)?.Provider);
        Assert.True(cache.Decision("nifty",end).GrowwReady);
        Assert.True(cache.Decision("nifty",end).UpstoxReady);
        cache.Reset("Groww","sensex");
        Assert.Null(cache.AtClose("sensex",end));
    }

    [Fact]
    public void LateContractDiscoveryOnlyAddsMissingMarketOnce()
    {
        var today = new DateOnly(2026,12,7);
        Instrument Contract(string market)
        {
            var spec = Future(market);
            var instrument = new Instrument(Guid.NewGuid(),spec.Exchange,spec.TradingSymbol,
                InstrumentSegment.FuturesAndOptions,InstrumentType.Future,At);
            instrument.UpdateBrokerMetadata("123","test",spec.ExpiryDate!.Value,null,spec.LotSize,5m);
            return instrument;
        }
        var candidates = ExpectedMarkets.Select(Contract).ToArray();
        foreach (var late in candidates)
        {
            var ready = candidates.Where(c => c != late).ToArray();
            Assert.Empty(WorkspaceFuturesStream.Missing(ready,ready,today));
            var missing = WorkspaceFuturesStream.Missing(ready,[.. candidates,late],today);
            Assert.Same(late,Assert.Single(missing));
            Assert.Empty(WorkspaceFuturesStream.Missing([.. ready,.. missing],candidates,today));
        }
    }

    [Fact]
    public void MalformedOrFrozenUpdatesDoNotKeepTheFuturesWatchdogsAlive()
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var seen = new Dictionary<string,DateTimeOffset>();
        var contracts = new ThreeFutures().Subscriptions();
        foreach (var key in contracts.Keys)
        {
            UpstoxIndexStreamCodec.ObserveFutures(FullFrame(At,key,101,100,1),At,contracts,cache,seen);
            var next = At.AddSeconds(12);
            UpstoxIndexStreamCodec.ObserveFutures(FullFrame(next,key,101,100,1),next,contracts,cache,seen);
            Assert.Equal(At,seen[key]);
            UpstoxIndexStreamCodec.ObserveFutures(FullFrame(next,key,101,200,0),next,contracts,cache,seen);
            Assert.Equal(At,seen[key]);
            var recoveredAt = next.AddSeconds(1);
            UpstoxIndexStreamCodec.ObserveFutures(FullFrame(recoveredAt,key,101,201,1),recoveredAt,contracts,cache,seen);
            Assert.Equal(recoveredAt,seen[key]);
        }
        var price = new GrowwOptionFeedRecovery(true);
        var depth = new GrowwOptionFeedRecovery(true);
        for (var i=0;i<=12;i++)
        {
            var at = At.AddSeconds(i);
            price.ObserveFuture("price",new(at,99,1000,null,null,null,null,null),at);
            depth.ObserveFuture("depth",new(at,null,null,null,99,2,101,5),at);
        }
        Assert.True(price.TryStartRenewal(At,At.AddSeconds(12)));
        Assert.False(depth.TryStartRenewal(At,At.AddSeconds(12)));
        Assert.False(price.TryStartRenewal(At,At.AddSeconds(15)));
        Assert.True(price.TryStartRenewal(At,At.AddSeconds(42)));
        var recovered = At.AddSeconds(72);
        price.ObserveFuture("price",new(recovered,101,1001,null,null,null,null,null),recovered);
        Assert.False(price.TryStartRenewal(At,recovered));
    }
}
