using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Application.Broker;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void DelayedNativeCountersProveScaleWithoutBorrowingAVolumeBatch(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        for (var i = 0; i < 3; i++)
        {
            var at = At.AddSeconds(i);
            var count = (100 + i * 2) * f.LotSize;
            cache.Observe(market, f.TradingSymbol, "Upstox", at, at, 99, count, f.LotSize, at, 99, 101);
            var later = at.AddMilliseconds(120);
            cache.Observe(market, f.TradingSymbol, "Upstox", later, later, 101, count+f.LotSize, f.LotSize, later, 99, 101);
            GrowwTick(cache, f, later.AddMilliseconds(40), count);
        }
        GrowwTick(cache, f, At.AddSeconds(3),105*f.LotSize);
        GrowwTick(cache, f, At.AddSeconds(4),107*f.LotSize);
        var health = cache.Inspect(market,"Groww",At.AddMinutes(1));
        Assert.Equal(f.LotSize,health.SingleStep);
        Assert.Equal(1,health.Samples);
        Assert.True(health.ClassifiedPercent < 40);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void SameContractRenewalRetainsPriorEvidenceAndRequiresFiveNewCleanMinutes(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        void Feed(int i)
        {
            var at = clock.Now = At.AddSeconds(i);
            var count = (500+i)*f.LotSize;
            cache.Observe(market, f.TradingSymbol, "Upstox", at, at, 99, count, f.LotSize, at, 99, 101);
            GrowwTick(cache, f, at, count);
        }
        for (int i = -5; i < 300; i++) Feed(i);
        var lastClose = clock.Now = At.AddMinutes(5);
        var warm = cache.Decision(market, lastClose);
        Assert.True(warm.UpstoxReady && warm.GrowwReady);
        clock.Now = lastClose.AddSeconds(30);
        cache.Renew(market, f.TradingSymbol, "Upstox", "full", clock.Now);
        cache.Renew(market, f.TradingSymbol, "Groww", "price", clock.Now);
        Assert.Null(cache.Read(market));
        Assert.Null(cache.AtClose(market, lastClose));
        foreach (string provider in new[] { "Upstox", "Groww" })
        {
            Assert.Equal("Ready", cache.Inspect(market, provider, lastClose).State);
            Assert.Equal("PriceRenewal", cache.Inspect(market, provider, lastClose.AddMinutes(1)).Detail);
            // A resubscription snapshot with the last observed volume is not a trade.
            Assert.False(cache.Observe(market, f.TradingSymbol, provider, clock.Now, clock.Now,
                99, 799*f.LotSize, f.LotSize, clock.Now, 99, 101, f.LotSize));
            Assert.Equal(0, cache.Inspect(market, provider, lastClose.AddMinutes(1)).Samples);
        }
        for (int i = 331; i < 660; i++)
        {
            if (i % 60 == 0)
            {
                clock.Now = At.AddSeconds(i);
                var cold = cache.Decision(market, clock.Now);
                Assert.False(cold.UpstoxReady || cold.GrowwReady);
            }
            Feed(i);
        }
        clock.Now = At.AddMinutes(11);
        var restored = cache.Decision(market, clock.Now);
        Assert.True(restored.UpstoxReady && restored.GrowwReady);
        Assert.Equal(60, restored.Selected!.Samples);
        Assert.Equal(100, restored.Selected.CoveragePercent);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void BrokenDepthInvalidatesCurrentIntervalButNotClosedEvidence(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        for (var i = -1; i < 300; i++) GrowwTick(cache,f,At.AddSeconds(i),i+200);
        var end = clock.Now = At.AddMinutes(5);
        Assert.True(cache.Decision(market,end).GrowwReady);
        cache.InvalidateGroww(market,"depth",end);
        GrowwTick(cache,f,end.AddMilliseconds(100),500,depth:false);
        Assert.True(cache.Decision(market,end).GrowwReady);
        Assert.Equal(0,cache.Inspect(market,"Groww",end.AddMinutes(1)).Samples);
        for (var i=1; i<60; i++) GrowwTick(cache,f,end.AddSeconds(i),500+i);
        clock.Now = end.AddMinutes(1);
        Assert.False(cache.Decision(market,clock.Now).GrowwReady);
        Assert.Equal("IncompleteMinute",cache.Inspect(market,"Groww",clock.Now).State);
        Assert.Equal("DepthWithdrawn",cache.Inspect(market,"Groww",clock.Now).Detail);
        cache.InvalidateGroww(market,"price",clock.Now);
        Assert.Equal("NoStream",cache.Inspect(market,"Groww",clock.Now).State);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void DepthAloneAndLateStartsNeverQualifyOrMaskAnExecutionGap(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        void Send(int second, int? volume)
        {
            var time = clock.Now = At.AddSeconds(second);
            cache.Observe(market, f.TradingSymbol, "Upstox", time, volume == null ? null : time,
                101, volume, 1, time, 99, 101);
        }
        PressureMinuteHealth Read(int minute) => cache.Inspect(market, "Upstox", At.AddMinutes(minute));
        Send(5, null);
        Send(125, 100);
        Send(126, 101);
        Assert.Equal("DepthWithoutVolumeUpdate", Read(1).Detail);
        Assert.Equal("NoDepthOrVolumeUpdate", Read(2).Detail);
        Assert.Equal("MissingMinuteStart", Read(3).Detail);
        Send(179, 102);
        Send(180, 103);
        for (int i = 181; i < 191; i++) Send(i, null);
        for (int i = 191; i < 240; i++) Send(i, i);
        clock.Now = At.AddMinutes(4);
        Assert.Equal("TradeGapOverEightSeconds", Read(4).Detail);
        Assert.Equal(50, Read(4).Samples);
        Assert.False(cache.Decision(market, clock.Now).UpstoxReady);
    }

    [Theory]
    [InlineData("nifty", "quiet")]
    [InlineData("sensex", "quiet")]
    [InlineData("nifty", "missed")]
    [InlineData("sensex", "missed")]
    [InlineData("nifty", "frozen")]
    [InlineData("sensex", "frozen")]
    [InlineData("nifty", "disconnect")]
    [InlineData("sensex", "disconnect")]
    [InlineData("nifty", "stale")]
    [InlineData("sensex", "stale")]
    public void QuietBookConfirmsContinuityNotTrades(string market, string scenario)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var contracts = new ThreeFutures().Subscriptions();
        var (key, contract) = contracts.Single(p => p.Value.Market == market);
        var f = Future(market);
        var seen = new Dictionary<string, DateTimeOffset>();
        var trade = At.AddSeconds(-5);
        var volume = 100 * f.LotSize;
        for (int i = -5; i < 300; i++)
        {
            var now = clock.Now = At.AddSeconds(i);
            var quiet = i % 60 is >= 10 and < 23 || scenario == "stale" && i >= 290;
            if (!quiet)
            {
                trade = now;
                volume += f.LotSize * (i % 60 == 23 && scenario == "missed" ? 2 : 1);
            }
            if (quiet && scenario == "disconnect") continue;
            var size = quiet && scenario == "frozen" ? 10 : 10 + i % 2;
            UpstoxIndexStreamCodec.ObserveFutures(FullFrame(now, key, 99, volume, f.LotSize,
                trade, size), now, contracts, cache, seen);
            if (!quiet) WorkspaceFuturesStream.ObserveGroww(cache, f, "price",
                new(now,99,volume,null,null,null,null,null),now);
            WorkspaceFuturesStream.ObserveGroww(cache, f, "depth",
                new(now,null,null,null,99,size,101,10),now);
            if (i == 21)
            {
                Assert.Equal(trade,seen[key]);
                Assert.Equal(scenario != "frozen",cache.QuietUpstox(contract,now));
                Assert.Equal(scenario != "frozen",cache.QuietGroww(f,now));
                Assert.Null(cache.Read(market));
            }
        }
        var end = clock.Now = At.AddMinutes(5);
        var d = cache.Decision(market,end);
        Assert.Equal(scenario == "quiet",d.UpstoxReady);
        Assert.Equal(scenario == "quiet",d.GrowwReady);
        foreach (var provider in new[] { "Upstox","Groww" })
        {
            var minute = cache.Inspect(market,provider,end);
            Assert.Equal(scenario is "quiet" or "stale" ? 1 : 0, minute.VerifiedPauses);
            if (scenario == "quiet")
            {
                Assert.Equal(47,minute.Samples);
                Assert.Equal(100,minute.ClassifiedPercent);
            }
            else if (scenario == "stale") Assert.Equal("StaleTrade",minute.State);
            else Assert.Equal("TradeGapOverEightSeconds",minute.Detail);
        }
        clock.Now = end.AddMilliseconds(12001);
        Assert.Null(cache.AtClose(market,end));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SparseSevenMinuteRunNeedsContinuousBooksEvenWithEnoughPrintsAndCoverage(bool loseBook)
    {
        // Observed sample counts, coverage percentages and decision offsets (16 Dec,
        // 13:37–13:43 IST). Synthetic timing and size, not reconstructed executions.
        int[] samples = [16, 12, 9, 8, 9, 8, 8];
        int[] coverage = [40, 44, 78, 61, 64, 76, 60];
        int[] delay = [6113, 1084, 2941, 770, 2709, 2979, 2725];
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var contracts = new ThreeFutures().Subscriptions();
        var lot = Future("nifty").LotSize;
        var start = At.AddMinutes(126);
        var last = start.AddSeconds(-1);
        var volume = 100 * lot;
        int qty = lot, price = 101, ready = 0;
        void Send(DateTimeOffset now, int size) => UpstoxIndexStreamCodec.ObserveFutures(
            FullFrame(now, "NSE_FO|123", price, volume, qty, last, size),now,contracts,cache);
        Send(last, 10);
        for (int minute = 0; minute < samples.Length; minute++)
        {
            var open = start.AddMinutes(minute);
            var count = samples[minute];
            int printed = 0;
            for (int second = 0; second < 60; second++)
            {
                var now = open.AddSeconds(second);
                if (loseBook && minute == 3 && second is >= 1 and < 12) continue;
                if (second == 0)
                {
                    last = now;
                    price = 100; // Inside spread, included only in the denominator.
                    qty = (100 - coverage[minute]) * lot;
                    volume += qty;
                }
                else if (second == 13 + printed * 46 / (count - 1))
                {
                    last = now;
                    price = 101;
                    qty = (++printed == count ? coverage[minute] - count + 1 : 1) * lot;
                    volume += qty;
                }
                Send(now,100 + second);
            }
            var end = open.AddMinutes(1);
            clock.Now = end.AddMilliseconds(delay[minute]);
            var health = cache.Inspect("nifty","Upstox",end);
            Assert.Equal(count,health.Samples);
            Assert.Equal(coverage[minute],health.ClassifiedPercent);
            if (cache.Decision("nifty",end).UpstoxReady) ready++;
        }
        Assert.Equal(loseBook ? 0 : 3, ready);
    }

    [Fact]
    public void AQuietBookCannotKeepAChangedOrConflictingContractAlive()
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future("nifty");
        var contract = new FuturesDisplayContract(f.Market, f.TradingSymbol);
        var contracts = new ThreeFutures().Subscriptions();
        const string key = "NSE_FO|123";
        for (int i = 0; i <= 35; i++)
        {
            var time = clock.Now = At.AddSeconds(i);
            var count = (100 + Math.Min(i,3)) * f.LotSize;
            UpstoxIndexStreamCodec.ObserveFutures(
                FullFrame(time,key,99,count,f.LotSize,At.AddSeconds(Math.Min(i,3)),10+i),
                time,contracts,cache);
            if (i <= 3) GrowwTick(cache,f,time,count);
            else WorkspaceFuturesStream.ObserveGroww(cache,f,"depth",
                new(time,null,null,null,99,10+i,101,10),time);
        }
        Assert.True(cache.QuietUpstox(contract,clock.Now));
        Assert.True(cache.QuietGroww(f,clock.Now));
        Assert.False(cache.QuietUpstox(contract with { Symbol = "NIFTY27JANFUT" },clock.Now));
        Assert.False(cache.QuietGroww(f,clock.Now.AddSeconds(5)));
        var now = clock.Now.AddSeconds(1);
        // A newer trade timestamp with the same counter is inconsistent, not quiet.
        UpstoxIndexStreamCodec.ObserveFutures(FullFrame(now,key,99,103*f.LotSize,f.LotSize),now,contracts,cache);
        Assert.False(cache.QuietUpstox(contract,now));
        Assert.False(cache.QuietGroww(f,now));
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
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void DelayedTradeUsesLastStrictlyEarlierBookDespiteOvertakingUpdates(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        for (var i = -1; i < 300; i++)
        {
            var at = At.AddSeconds(i);
            void Depth(int offset, decimal bid, decimal ask)
            {
                var time = at.AddMilliseconds(offset);
                cache.Observe(market, f.TradingSymbol, "Upstox", time, null, null, null, null, time, bid, ask);
            }
            Depth(-100, 99, 101);
            // The old two-deep cache lost the pre-trade book to these newer books.
            Depth(0, 101, 103);
            Depth(30, 101, 103);
            Depth(70, 101, 103);
            clock.Now = at.AddMilliseconds(150);
            for (var duplicate=0; duplicate<2; duplicate++)
                cache.Observe(market, f.TradingSymbol, "Upstox", clock.Now, at, 101,
                    (i+100)*f.LotSize, f.LotSize, clock.Now, 101, 103);
        }
        var close = clock.Now = At.AddMinutes(5);
        var result = cache.Decision(market, close);
        Assert.True(result.UpstoxReady);
        Assert.Equal(60, result.Selected!.Samples);
        Assert.Equal(100, result.Selected.Buy);
        Assert.Equal(100, result.Selected.FiveMinuteBuy);
        Assert.Equal(100, result.Selected.CoveragePercent);
        clock.Now = close.AddSeconds(12).AddMilliseconds(1);
        Assert.Null(cache.AtClose(market, close));
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void GrowwNeedsProvenScaleAndFiveCleanMinutesAndCannotCountBatches(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        for (var i = -5; i < 300; i++)
        {
            var at = clock.Now = At.AddSeconds(i);
            var volume = (100+i)*f.LotSize;
            if (i < -2)
                cache.Observe(market, f.TradingSymbol, "Upstox", at, at, 99, volume, f.LotSize, at, 99, 101);
            GrowwTick(cache, f, at, volume);
            if (i == -3) Assert.Equal(0, cache.Inspect(market, "Groww", At).Samples);
            if (i == 239)
            {
                clock.Now = At.AddMinutes(4);
                Assert.False(cache.Decision(market, clock.Now).GrowwReady);
            }
        }
        var close = clock.Now = At.AddMinutes(5);
        var decision = cache.Decision(market, close);
        Assert.True(decision.GrowwReady);
        var health = cache.Inspect(market, "Groww", close);
        Assert.Equal("Ready", health.State);
        Assert.Equal(f.LotSize, health.SingleStep);
        Assert.Equal(60, decision.Selected!.Samples);
        Assert.Equal(0, decision.Selected.FiveMinuteBuy);
        GrowwTick(cache, f, close, 401*f.LotSize);
        GrowwTick(cache, f, close.AddSeconds(1), 402*f.LotSize);
        clock.Now = close.AddSeconds(1);
        var incomplete = cache.Read(market)![0];
        Assert.Equal(1, incomplete.Samples);
        Assert.Equal(33, incomplete.CoveragePercent);
        cache.Reset("Groww",market);
        for (var i=2; i<16; i++) GrowwTick(cache, f, close.AddSeconds(i), (401+i)*f.LotSize);
        clock.Now = close.AddSeconds(16);
        Assert.Null(cache.Read(market));
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void NeitherOneMatchingCounterNorRepeatedPrintsCanProveGrowwScale(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        for (var i = 0; i < 60; i++)
        {
            var at = clock.Now = At.AddSeconds(i);
            var samePrice = i < 2 ? 99 : 101;
            var volume = (100+i)*f.LotSize;
            cache.Observe(market, f.TradingSymbol, "Upstox", at, at, samePrice, volume, f.LotSize, at, 99, 101);
            GrowwTick(cache, f, at, volume);
        }
        var end = clock.Now = At.AddMinutes(1);
        var health = cache.Inspect(market, "Groww", end);
        Assert.Equal(0, health.Samples);
        Assert.Equal(59, health.IncompleteSize);
        Assert.Equal(1, health.SingleStep);
        Assert.False(cache.Decision(market, end).GrowwReady);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void DelayedTradeCannotSkipWithdrawalUseFutureBookOrChangeClosedMinute(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        var f = Future(market);
        void Book(int ms, decimal? bid, decimal? ask)
        {
            var t = At.AddMilliseconds(ms);
            cache.Observe(market, f.TradingSymbol, "Upstox", t, null, null, null, null, t, bid, ask);
        }
        cache.Observe(market, f.TradingSymbol, "Upstox", At, At, 101, 50, 1, At, 99, 101);
        Book(100, null, null);
        Book(210, 99, 101);
        Book(220, 99, 101);
        cache.Observe(market, f.TradingSymbol, "Upstox", At.AddMilliseconds(300),
            At.AddMilliseconds(200), 101, 51, 1, null, null, null);
        var close = At.AddMinutes(1);
        var stats = cache.Inspect(market, "Upstox", close);
        Assert.Equal(0, stats.Samples);
        Assert.Equal(1, stats.MissingBook);
        Book(59000, 99, 101);
        cache.Observe(market, f.TradingSymbol, "Upstox", close.AddSeconds(1),
            close.AddMilliseconds(-100), 101, 52, 1, null, null, null);
        Assert.Equal(stats, cache.Inspect(market, "Upstox", close));
    }
}
