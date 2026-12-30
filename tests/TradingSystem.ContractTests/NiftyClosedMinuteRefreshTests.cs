using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class NiftyClosedMinuteRefreshTests
{
    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public void SensexStandbySeparatesUnpublishedBarsFromZeroVolume(string source)
    {
        var end = new DateTimeOffset(2026,12,30,12,17,0,TimeSpan.FromMinutes(330)).ToUniversalTime();
        var row = new GrowwHistoricalCandle("2026-12-30T12:16:00",100,110,90,105,20,null);
        var prior = row with { SourceTimestamp = "2026-12-30T12:15:00" };
        string Check(params GrowwHistoricalCandle[] bars) =>
            GrowwSensexFuturesMarketDataService.CheckSensexStandby(new(bars, null, 1) { Source = source }, source, end);
        Assert.Equal("BarAbsent", Check(prior));
        Assert.Equal("NoPositiveVolume", Check(prior, row with { Volume = 0 }));
        Assert.Equal("MissingBaseline", Check(row));
        Assert.Equal("ConflictingBars", Check(prior, row, row with { Volume = 60 }));
        Assert.Equal("Confirmed", Check(prior,row));
        Assert.Equal("WrongSourceOrInterval", GrowwSensexFuturesMarketDataService.CheckSensexStandby(
            new([prior,row],null,1) { Source = source }, source == "Groww" ? "Upstox" : "Groww", end));
    }

    [Fact]
    public void Sensex1158BothBarsMissingAfterLongLookupGetsFreshBoundedRepair()
    {
        var end = new DateTimeOffset(2026, 12, 30, 11, 58, 0, TimeSpan.FromMinutes(330)).ToUniversalTime();
        DateTimeOffset At(int ms) => end.AddMilliseconds(ms);
        bool Read(bool scheduled, bool future, int fetched) =>
            UpstoxPaperDataClient.NeedsMinuteRefresh(At(fetched), new([],null,1), At(466), At(480),
                At(196), entryMinute: true, requireVolume: future, scheduledClose: scheduled);
        foreach (var future in new[] { true, false })
        {
            Assert.True(Read(true, future, 404));
            Assert.False(Read(false, future, 404));
            Assert.False(Read(true, future, 475));
        }
        var gate = new NiftyClosedMinuteRefresh(4, 50);
        var first = new NativeMinuteAttempt(196,404) { CurrentSpot = false, CurrentFuture = false,
            RequestedSpot = true, FutureSavedMs = 467, SpotSavedMs = 459 };
        var retry = first with { BeganMs = 466, RequestedMs = 480, FutureSavedMs = 504, SpotSavedMs = 495 };
        var trace = new NativeMinuteTrace("Upstox",end,first,retry);
        Assert.True(gate.Begin(At(196),"Upstox"));
        Assert.True(gate.Begin(At(466),"Upstox",true));
        Assert.False(gate.RepairSensexFuture(At(825),"Upstox",trace));
        foreach (var invalid in new[] { retry with { CurrentSpot = null }, retry with { CurrentFuture = true },
            retry with { Failure = "Timeout" }, retry with { ProviderMismatch = true }, retry with { SpotSavedMs = null } })
            Assert.False(gate.RepairSensexFuture(At(825),"Upstox",trace with { Retry = invalid }, true));
        Assert.True(gate.RepairSensexFuture(At(825),"Upstox",trace,true));
        Assert.False(gate.RepairSensexFuture(At(1050),"Upstox",trace,true));
        Assert.True(gate.Begin(At(4200),"Upstox"));
    }

    [Fact]
    public void SensexFutureOnlyAcceptsExactPublishedMinuteFromSnapshot()
    {
        var end = new DateTimeOffset(2026,12,30,11,58,0,TimeSpan.FromMinutes(330)).ToUniversalTime();
        var stamp = end.AddMinutes(-1).ToUnixTimeMilliseconds();
        const string key = "BSE_FO|121";
        object Row(string id,long ts,int volume) => new { instrument_token = id,
            prev_ohlc = new { ts, open = 82100, high = 82110, low = 82090, close = 82101, volume },
            live_ohlc = new { ts = stamp, open = 82000, high = 82100, low = 82000, close = 82050, volume = 50 } };
        GrowwHistoricalCandle? Parse(object data) => UpstoxPaperDataClient.SensexPrevious(
            System.Text.Json.JsonSerializer.SerializeToElement(new { status = "success", data }), key, end);
        var valid = Row(key, stamp, 20);
        var bar = Parse(new { valid });
        Assert.Equal("2026-12-30T11:57:00",bar!.SourceTimestamp);
        Assert.Equal(82101m,bar.Close);
        Assert.Equal(20,bar.Volume);
        Assert.Null(Parse(new { valid, duplicate = valid }));
        Assert.Null(Parse(new { stale = Row(key, stamp-60000, 20) }));
        Assert.Null(Parse(new { forming = Row(key, stamp+60000, 20) }));
        Assert.Null(Parse(new { wrong = Row("BSE_FO|122", stamp, 20) }));
        Assert.Null(Parse(new { empty = Row(key, stamp, 0) }));
    }

    [Fact]
    public void SensexFutureRetryDoesNotReuseAnEmptyOrZeroVolumeClose()
    {
        var close = new DateTimeOffset(2026, 12, 30, 11, 6, 0, TimeSpan.FromMinutes(330)).ToUniversalTime();
        var contract = new Instrument(Guid.NewGuid(), "BSE", "SENSEX27JANFUT", InstrumentSegment.FuturesAndOptions,
            InstrumentType.Future, close);
        var future = UpstoxPaperDataClient.EntryFuture(contract);
        Assert.True(future);
        var placeholder = new GrowwHistoricalCandle("2026-12-30T11:05:00", 100, 101, 99, 100, 0, null);
        bool Retry(params GrowwHistoricalCandle[] rows) => UpstoxPaperDataClient.NeedsMinuteRefresh(
            close.AddMilliseconds(140), new(rows, null, 1), close.AddMilliseconds(430), close.AddMilliseconds(450),
            close.AddMilliseconds(105), entryMinute: future, requireVolume: future, scheduledClose: true);
        Assert.True(Retry());
        Assert.True(Retry(placeholder));
        Assert.False(Retry(placeholder with { Volume = 10 }));
    }

    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public void RepeatedSensexPublicationMissGetsBoundedFreshReadsOnly(string source)
    {
        var close = new DateTimeOffset(2026, 12, 30, 11, 6, 0, TimeSpan.FromMinutes(330)).ToUniversalTime();
        DateTimeOffset At(int ms) => close.AddMilliseconds(ms);
        var gate = new NiftyClosedMinuteRefresh(4, 50);
        var miss = new NativeMinuteAttempt(85, 95) { FutureSavedMs = 190, CurrentFuture = false };
        var retry = miss with { BeganMs = 430, FutureSavedMs = 565 };
        var trace = new NativeMinuteTrace(source, close, miss, retry);
        Assert.True(gate.Begin(At(85), source));
        Assert.True(gate.Begin(At(430), source, true));
        Assert.False(gate.RepairSensexFuture(At(790), source, trace with { Retry = retry with { Failure = "Timeout" } }));
        Assert.True(gate.RepairSensexFuture(At(790), source, trace));
        Assert.False(gate.RepairSensexFuture(At(910), source, trace));
        Assert.True(gate.Begin(At(4090), source));
        var late = retry with { BeganMs = 4090, FutureSavedMs = 4220 };
        Assert.False(gate.RepairSensexFuture(At(8600), source, trace with { Retry = late with { CurrentFuture = true } }));
        Assert.True(gate.RepairSensexFuture(At(8600), source, trace with { Retry = late }));
        Assert.False(gate.RepairSensexFuture(At(9600), source, trace with { Retry = late }));
        gate.Confirm();
        Assert.False(gate.Begin(At(12000), source, true));
    }

    [Theory]
    [InlineData("Groww", "Upstox")]
    [InlineData("Upstox", "Groww")]
    public void SlowSensexPublicationMissCanUseOnlyItsUnusedEarlySlot(string source, string other)
    {
        var close = new DateTimeOffset(2026, 12, 30, 10, 20, 0, TimeSpan.FromMinutes(330)).ToUniversalTime();
        DateTimeOffset At(int ms) => close.AddMilliseconds(ms);
        var gate = new NiftyClosedMinuteRefresh(4, 50);
        var miss = new NativeMinuteAttempt(116, 122) { FutureSavedMs = 790, CurrentFuture = false };
        var trace = new NativeMinuteTrace(source, close, miss);
        Assert.True(gate.Begin(At(116), source));
        Assert.False(gate.RepairSensexFuture(At(799), source, trace with { Provider = other }));
        Assert.False(gate.RepairSensexFuture(At(799), source, trace with { EndUtc = close.AddMinutes(-1) }));
        foreach (var invalid in new[] { miss with { Failure = "Timeout" }, miss with { CurrentFuture = true },
            miss with { CurrentFuture = null }, miss with { RequestedSpot = true, CurrentSpot = false },
            miss with { ProviderMismatch = true }, miss with { FutureSavedMs = null } })
            Assert.False(gate.RepairSensexFuture(At(799), source, trace with { First = invalid }));
        Assert.True(gate.RepairSensexFuture(At(800), source, trace));
        Assert.False(gate.RepairSensexFuture(At(1300), source, trace));
        Assert.True(gate.Begin(At(4116), source));
        Assert.True(gate.Begin(At(60116), source));
        Assert.True(gate.Begin(At(60440), source, true));
        Assert.False(gate.RepairSensexFuture(At(60990), source, trace with { EndUtc = close.AddMinutes(1) }));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void LateMarketSwitchCanRecoverAnUnpublishedCloseOnItsOwnScheduledRetry(bool nifty, bool future)
    {
        var close = new DateTimeOffset(2026, 12, 28, 13, 49, 0, TimeSpan.FromMinutes(330)).ToUniversalTime();
        var current = new GrowwHistoricalCandle("2026-12-28T13:48:00", 100, 102, 99, 101, 0, null);
        bool Read(int fetched, bool worker, params GrowwHistoricalCandle[] rows) =>
            UpstoxPaperDataClient.NeedsMinuteRefresh(close.AddMilliseconds(fetched), new(rows, null, 1),
                close.AddMilliseconds(20822), close.AddMilliseconds(20874), close.AddMilliseconds(16740),
                entryMinute: true, requireVolume: future, niftyPair: nifty, scheduledClose: worker);
        Assert.True(Read(17707, true));
        Assert.False(Read(17707, false));
        Assert.False(Read(20700, true));
        Assert.Equal(future, Read(17707, true, current));
        Assert.False(Read(17707, true, current with { Volume = 1 }));
    }

    [Fact]
    public void UnpublishedNiftyPairAt1153GetsFreshReadsWithoutRepeatingRequestsOrRetryingErrors()
    {
        var close = new DateTimeOffset(2026, 12, 23, 11, 53, 0, TimeSpan.FromMinutes(330)).ToUniversalTime();
        DateTimeOffset At(int ms) => close.AddMilliseconds(ms);
        var gate = new NiftyClosedMinuteRefresh(4, 50);
        var missing = new NativeMinuteAttempt(418, 439) { CurrentSpot = false, CurrentFuture = false };
        var trace = new NativeMinuteTrace("Upstox", close, new(120, 134), missing);
        Assert.True(gate.Begin(At(120), "Upstox"));
        Assert.True(gate.Begin(At(418), "Upstox", true));
        Assert.False(gate.RepairPair(At(799), trace));
        Assert.False(gate.RepairPair(At(810), trace with { Provider = "Groww" }));
        Assert.False(gate.RepairPair(At(810), trace with { EndUtc = close.AddMinutes(-1) }));
        foreach (var rejected in new[] { missing with { Failure = "Timeout" }, missing with { ProviderMismatch = true },
            missing with { CurrentFuture = null }, missing with { CurrentSpot = true, CurrentFuture = true } })
            Assert.False(gate.RepairPair(At(810), trace with { Retry = rejected }));
        Assert.True(gate.RepairPair(At(818), trace));
        Assert.False(gate.RepairPair(At(918), trace));
        Assert.True(gate.Begin(At(4120), "Upstox"));
        Assert.False(gate.RepairPair(At(8499), trace));
        Assert.True(gate.RepairPair(At(8510), trace));
        Assert.False(gate.RepairPair(At(8610), trace));
        gate.Confirm();
        Assert.False(gate.Begin(At(12000), "Upstox"));
    }

    [Fact]
    public void CachedEarlyMissCannotConsumeTheFourSecondRetryAndZeroVolumeIsNotReadyForFutures()
    {
        var close = new DateTimeOffset(2026, 12, 23, 11, 53, 0, TimeSpan.FromMinutes(330)).ToUniversalTime();
        var row = new GrowwHistoricalCandle("2026-12-23T11:52:00", 100, 102, 99, 101, 0, null);
        bool Refresh(int fetched, int request, bool future, params GrowwHistoricalCandle[] rows) =>
            UpstoxPaperDataClient.NeedsMinuteRefresh(close.AddMilliseconds(fetched), new(rows, null, 1),
                close.AddMilliseconds(request), close.AddMilliseconds(request + 15), close.AddMilliseconds(fetched - 71),
                entryMinute: true, requireVolume: future, niftyPair: true);
        Assert.True(Refresh(489, 818, true));
        Assert.True(Refresh(489, 4120, false));
        Assert.True(Refresh(900, 4120, true, row));
        Assert.False(Refresh(900, 4120, false, row));
        Assert.False(Refresh(900, 4120, true, row with { Volume = 5 }));
        Assert.False(Refresh(4180, 4250, true));
        Assert.True(Refresh(4800, 8500, true));
        Assert.False(Refresh(9000, 12000, true));
        Assert.True(Refresh(9000, 17000, true));
        Assert.False(Refresh(9000, 17000, true, row with { Volume = 5 }));
        Assert.False(Refresh(17100, 23000, true));
        Assert.True(Refresh(17100, 32000, true));
        Assert.True(Refresh(32300, 47000, true));
        var published = row with { Volume = 18 };
        Assert.Empty(NiftyClosedMinuteRefresh.PublishedFutures(new([row], null, 1)).Candles);
        Assert.Equal(published, Assert.Single(NiftyClosedMinuteRefresh.PublishedFutures(new([row, published], null, 1)).Candles));
    }

    [Fact]
    public void BothMarketsCanImportAll375ClosedMinutesWithoutPollingAfterTheFinalMinute()
    {
        var open = new DateTimeOffset(2026, 12, 15, 9, 15, 0, TimeSpan.FromMinutes(330));
        foreach (var market in new[] { TradingMarketCatalog.Nifty, TradingMarketCatalog.Sensex })
        {
            var gate = new NiftyClosedMinuteRefresh(4);
            var closes = new List<DateTimeOffset>();
            for (int second = -1; second <= 376 * 60; second++)
            {
                var at = open.AddSeconds(second);
                if (!GrowwSensexFuturesMarketDataService.MinuteDue(market, at, out var final) ||
                    !gate.Begin(at, "Groww")) continue;
                Assert.Equal(second >= 375 * 60, final);
                closes.Add(NiftyClosedMinuteRefresh.CloseAt(at));
                gate.Confirm();
            }
            Assert.Equal(Enumerable.Range(1, 375).Select(i => open.AddMinutes(i)), closes);
            Assert.False(GrowwSensexFuturesMarketDataService.MinuteDue(market, open.AddDays(4).AddMinutes(375), out _));
        }
    }

    [Fact]
    public void PreviousMinutePollingDoesNotDelayTheNextSignalAndLatePublicationGetsOneRetry()
    {
        var close = new DateTimeOffset(2026,12,9,8,5,0,TimeSpan.Zero);
        var gate = new NiftyClosedMinuteRefresh();
        Assert.True(gate.Begin(close.AddSeconds(-4), "Upstox"));
        gate.Confirm();
        Assert.False(gate.Begin(close, "Upstox"));
        Assert.True(gate.Begin(close.AddSeconds(2), "Upstox"));
        Assert.False(gate.Begin(close.AddSeconds(3), "Upstox"));
        Assert.True(gate.Begin(close.AddSeconds(17), "Upstox"));
        Assert.False(gate.Begin(close.AddSeconds(24), "Upstox"));
        gate.Confirm();
        Assert.False(gate.Begin(close.AddSeconds(36), "Upstox"));
        Assert.True(gate.Begin(close.AddMinutes(1).AddSeconds(1), "Upstox"));
    }

    [Fact]
    public void ProviderSwitchDoesNotInheritAnotherProvidersCompletedPair()
    {
        var gate = new NiftyClosedMinuteRefresh();
        var at = new DateTimeOffset(2026,12,9,8,5,2,TimeSpan.Zero);
        Assert.True(gate.Begin(at, "Groww"));
        gate.Confirm();
        Assert.True(gate.Begin(at.AddSeconds(2), "Upstox"));
        Assert.False(gate.Begin(at.AddSeconds(3), "Groww"));
        Assert.False(gate.Begin(at.AddSeconds(4), "Upstox"));
        Assert.True(gate.Begin(at.AddSeconds(17), "Upstox"));
        Assert.False(gate.Begin(at.AddSeconds(18), "Groww"));
        Assert.False(gate.Begin(at.AddSeconds(34), "Upstox"));
    }
}
