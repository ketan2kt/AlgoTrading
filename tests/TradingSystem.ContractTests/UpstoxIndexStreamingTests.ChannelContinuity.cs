using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData("nifty", "moving")]
    [InlineData("sensex", "moving")]
    [InlineData("nifty", "invalid")]
    [InlineData("sensex", "invalid")]
    [InlineData("nifty", "intermittent")]
    [InlineData("sensex", "frozen")]
    public void DeeperBookCanProveDeliveryButNeverContributesPrints(string market, string scenario)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        var contracts = new ThreeFutures().Subscriptions();
        var (key, contract) = contracts.Single(p => p.Value.Market == market);
        var volume = 100 * f.LotSize;
        var trade = At.AddSeconds(-5);
        var moving = scenario == "moving";
        for (var i = -5; i < 300; i++)
        {
            var now = clock.Now = At.AddSeconds(i);
            var quiet = i % 60 is >= 10 and < 23;
            if (!quiet) { trade = now; volume += f.LotSize; }
            int? size = scenario == "frozen" ? 50 : scenario == "intermittent" && i % 2 == 0 ? null : 100 + i;
            var crossed = scenario == "invalid";
            UpstoxIndexStreamCodec.ObserveFutures(FullFrame(now, key, 101, volume, f.LotSize,
                trade, 10, size, crossed), now, contracts, cache);
            if (!quiet) WorkspaceFuturesStream.ObserveGroww(cache, f, "price",
                new(now, 101, volume, null, null, null, null, null), now);
            WorkspaceFuturesStream.ObserveGroww(cache, f, "depth",
                new(now, null, null, null, 99, 10, 101, 10)
                { SecondLevel = size.HasValue ? new PressureDepthLevel(crossed ? 102 : 98, size.Value, 102, 10) : null }, now);
            if (i == 21)
            {
                Assert.Equal(moving, cache.QuietUpstox(contract, now));
                Assert.Equal(moving, cache.QuietGroww(f, now));
                Assert.Null(cache.Read(market));
            }
        }
        var end = clock.Now = At.AddMinutes(5);
        foreach (var provider in new[] { "Upstox", "Groww" })
        {
            var health = cache.Inspect(market, provider, end);
            Assert.Equal(47, health.Samples);
            Assert.Equal(moving ? 1 : 0, health.VerifiedPauses);
            Assert.Equal(moving ? "Ready" : "IncompleteMinute", health.State);
        }
    }

    private static GrowwQuote NativeSpot(decimal price, DateTimeOffset stamp) =>
        new(price, stamp.ToUnixTimeMilliseconds(), null, null, null, null, null, null, null);

    [Fact]
    public void OnlyNativeTimelyGrowwSpotCanRecoverMissingSensexClose()
    {
        var s = new OptionSession(fault: "spot");
        var quotes = new WorkspaceIndexQuoteCache(s.Time, s.Cache);
        var request = new GrowwQuoteRequest("BSE", "CASH", "SENSEX");
        var stamp = OptionEnd.AddSeconds(-1);
        var spot = NativeSpot(84500, stamp);
        quotes.Observe(request, spot with { LastTradeTimeEpochMilliseconds = null, ObservedAtUtc = stamp }, stamp);
        quotes.Observe(request, spot with { Source = "Upstox" }, stamp);
        quotes.Observe(request with { TradingSymbol = "NIFTY" }, spot, stamp);
        quotes.Observe(request, spot, OptionEnd);
        quotes.Observe(request, spot, stamp.AddMilliseconds(-1));
        quotes.Observe(request, NativeSpot(84500, stamp.AddSeconds(-4)), stamp);
        quotes.Observe("sensex", 84500, "Groww", stamp, stamp);
        Assert.Null(s.Cache.SubscriptionAtm(OptionEnd));
        Assert.Null(s.Cache.AtClose("sensex", OptionEnd));
        quotes.Observe(request, spot, stamp);
        Assert.Equal(84500, s.Cache.SubscriptionAtm(OptionEnd));
        quotes.Observe(request, NativeSpot(84900, OptionEnd), OptionEnd);
        Assert.True(s.Cache.AtClose("sensex", OptionEnd)?.QualifiedAt(OptionEnd));
        s.Cache.Reset("Groww");
        Assert.Null(s.Cache.AtClose("sensex", OptionEnd));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("batched", false)]
    [InlineData("stock", false)]
    public void GrowwCannotReplaceValidUpstoxMarkOrBypassRequiredEvidence(string fault, bool ready)
    {
        var s = new OptionSession(fault: fault);
        var quotes = new WorkspaceIndexQuoteCache(s.Time, s.Cache);
        var stamp = OptionEnd.AddMilliseconds(-50);
        quotes.Observe(new("BSE", "CASH", "SENSEX"), NativeSpot(ready ? 84900 : 84500, stamp), stamp);
        Assert.Equal(84500, s.Cache.SubscriptionAtm(OptionEnd));
        Assert.Equal(ready, s.Cache.AtClose("sensex", OptionEnd) != null);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void CurrentChangingNativePriceFramesPreventChurnButNeverCreateSamples(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        var recovery = new GrowwOptionFeedRecovery(true);
        for (var i = 0; i <= 30; i++)
        {
            var at = clock.Now = At.AddSeconds(i);
            var update = new GrowwFeedPoint(at, 101, 100 * f.LotSize, null, null, null, null, null)
                { AggregateBid = 500 + i, AggregateAsk = 500 };
            recovery.ObserveFuture("price", update, at);
            WorkspaceFuturesStream.ObserveGroww(cache, f, "price", update, at);
            Assert.Equal(i == 30, recovery.TryStartRenewal(At, at));
        }
        Assert.Null(cache.Read(market));
        var end = clock.Now = At.AddMinutes(1);
        Assert.Equal(0, cache.Inspect(market, "Groww", end).Samples);
        Assert.False(cache.Decision(market, end).GrowwReady);
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("future")]
    [InlineData("stale")]
    [InlineData("replayed")]
    [InlineData("missing")]
    public void HeartbeatsAndInvalidPricesDoNotDeferPriceRecovery(string scenario)
    {
        var recovery = new GrowwOptionFeedRecovery(true);
        var price = new GrowwFeedPoint(At, 101, 100, null, null, null, null, null)
            { AggregateBid = 500, AggregateAsk = 500 };
        recovery.ObserveFuture("price", price, At);
        var now = At.AddSeconds(12);
        var at = scenario switch
        {
            "future" => now.AddSeconds(1), "stale" => now.AddSeconds(-5), "replayed" => At, _ => now
        };
        recovery.ObserveFuture("price", price with { SourceAtUtc = at,
            AggregateBid = scenario == "unchanged" ? 500 : 550,
            AggregateAsk = scenario == "missing" ? null : 500 }, now);
        Assert.True(recovery.TryStartRenewal(At, now));
    }

    [Theory]
    [InlineData("nifty", false)]
    [InlineData("sensex", false)]
    [InlineData("nifty", true)]
    [InlineData("sensex", true)]
    public void OvertakingBookPreservesEarlierProofButNeverQualifiesUnknownVolume(string market, bool batch)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        var oldTime = At.AddSeconds(-5);
        var volume = 100 * f.LotSize;
        for (var i = -5; i < 300; i++)
        {
            var time = clock.Now = At.AddSeconds(i);
            void Book(DateTimeOffset at, int size)
            {
                cache.Observe(market, f.TradingSymbol, "Upstox", at, oldTime, 101, volume, f.LotSize,
                    at, 99, 101, bidSize:size, askSize:20);
                WorkspaceFuturesStream.ObserveGroww(cache, f, "depth",
                    new(at,null,null,null,99,size,101,20),at);
            }
            if (i%60 is >=10 and <23) { Book(time,100+i); continue; }
            if (i%60 == 23) Book(time.AddMilliseconds(50),500);
            var receipt = time.AddMilliseconds(150);
            oldTime = time;
            volume += (batch && i%60 == 23 ? 2 : 1) * f.LotSize;
            cache.Observe(market, f.TradingSymbol, "Upstox", receipt, time, 101, volume, f.LotSize,
                receipt, 99, 101, bidSize:100+i, askSize:20);
            WorkspaceFuturesStream.ObserveGroww(cache, f, "price",
                new(time,101,volume,null,null,null,null,null),receipt);
            WorkspaceFuturesStream.ObserveGroww(cache, f, "depth",
                new(receipt,null,null,null,99,100+i,101,20),receipt);
        }
        var end = clock.Now = At.AddMinutes(5);
        foreach (var provider in new[]{"Upstox","Groww"})
        {
            var health = cache.Inspect(market,provider,end);
            if (batch)
            {
                Assert.Equal(0, health.VerifiedPauses);
                Assert.Equal("TradeGapOverEightSeconds", health.Detail);
                Assert.Equal("unverified volume jump", health.FirstGap);
                continue;
            }
            Assert.Equal(47,health.Samples);
            Assert.Equal(1,health.VerifiedPauses);
            Assert.Equal("Ready",health.State);
        }
        var check = cache.Decision(market,end);
        Assert.Equal(!batch, check.UpstoxReady);
        Assert.Equal(!batch, check.GrowwReady);
    }
}
