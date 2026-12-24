using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SplitGrowwMessagesOrExactNativeRepairWakeOnlyTheMatchingEntryLane(bool needsNative)
    {
        var clock = new Clock { Now = At.AddMinutes(-1) };
        var (root, future) = NiftyFixture(clock);
        var groww = root.For("Groww");
        groww.Track(future);
        groww.Bind(FutureKey);
        var start = At.AddMinutes(-1);
        var index = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, start);
        index.UpdateIndexBrokerMetadata("101","NSE-NIFTY");
        var topic = GrowwDecisionStream.Select([index, future], DateOnly.FromDateTime(At.Date))
            .Single(i => i.Type == InstrumentType.Future);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var wake = root.WaitAsync(cancel.Token).AsTask();
        var peer = root.WaitSensexAsync(cancel.Token).AsTask();
        for (int j = -1; j < 60; j++)
        {
            var t = start.AddSeconds(j);
            clock.Now = t.AddMilliseconds(50);
            groww.Print(NiftyDecisionFeed.CashKey, t, clock.Now, 23000 + j, null);
            groww.Print(NiftyDecisionFeed.SensexKey, t, clock.Now, 78000 + j, null);
            GrowwDecisionStream.Observe(groww, topic, "price",
                new(t, 23100+j, 0, null, null, null, null, null), clock.Now);
            if (!needsNative || j is < 25 or > 35)
                GrowwDecisionStream.Observe(groww, topic, "price",
                    new(t.AddMilliseconds(20), null, 1001+j, null, null, null, null, null), clock.Now);
        }
        clock.Now = At.AddMilliseconds(90);
        groww.Pulse();
        Assert.True(await peer);
        Assert.False(wake.IsCompleted);
        groww.ObserveSpot(At, clock.Now, 23060);
        if (needsNative)
        {
            Assert.False(wake.IsCompleted);
            var request = Assert.IsType<NiftyDecisionFeed.GrowwRequest>(groww.MissingFuture(At));
            var stamp = start.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            clock.Now = At.AddMilliseconds(360);
            Assert.True(groww.SupplyFuture(request, new([new(stamp,23100,23159,23100,23159,60,null)], null, 1)));
        }
        Assert.True(await wake);
        Assert.True(clock.Now < At.AddSeconds(1));
        List<Candle> cash = [new(Guid.NewGuid(), index.Id, start.AddMinutes(-1), 60, 23000, 23020, 22900, 23001, 0, "Groww")];
        List<Candle> fut = [new(Guid.NewGuid(), future.Id, start.AddMinutes(-1), 60, 23100, 23120, 23000, 23101, 20, "Groww")];
        Assert.NotNull(groww.Complete(index.Id, future.Id, cash, fut));
        Assert.Equal(60, fut[^1].Volume);
        Assert.Equal(23159, fut[^1].Close);
        Assert.Equal(23059, cash[^1].Close);
        Assert.Null(root.Reference(At));
        Assert.Equal(needsNative ? "stream/native" : "stream/stream", groww.Trace());
    }

    private sealed class RestartOwner(CancellationTokenSource stop) : IWorkspaceIndexStreamOwner, IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopped => default;
        public CancellationToken ApplicationStopping => stop.Token;
        public void StopApplication() => stop.Cancel();
        internal readonly TaskCompletionSource Acquired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task RunAsync(Func<CancellationToken, Task> work, CancellationToken token)
        {
            Acquired.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Released.TrySetResult(); }
        }
    }

    [Fact]
    public async Task ApplicationStoppingReleasesStreamWithoutWaitingForOtherServicesToDrain()
    {
        using var stop = new CancellationTokenSource();
        var owner = new RestartOwner(stop);
        var clock = new Clock();
        var cache = new WorkspaceIndexQuoteCache(clock);
        using var service = new UpstoxIndexStreamingService(new RecoveringTransport(clock, cache, stop),
            owner, Config(), Options.Create(new LiveNiftyOptions { Enabled = true }), cache, clock,
            NullLogger<UpstoxIndexStreamingService>.Instance, lifetime: owner);
        await service.StartAsync(default);
        await owner.Acquired.Task.WaitAsync(TimeSpan.FromSeconds(3));
        owner.StopApplication();
        await owner.Released.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.StopAsync(default);
    }

    [Fact]
    public void FailedProbeDoesNotRenewOrInventReadyStateForEitherMarket()
    {
        var clock = new Clock();
        using var routing = new PaperDataSource(null!, clock);
        routing.RecordReady("NIFTY", "Groww");
        clock.Now = At.AddSeconds(16);
        routing.RecordProbe("nifty", "Groww", "FNOHistory", "TimeoutException", clock.GetTimestamp());
        Assert.Equal("FNOHistory", routing.LastProbe("NIFTY", "Groww")!.Stage);
        Assert.False(routing.IsReady("NIFTY", "Groww"));
        Assert.False(routing.IsReady("SENSEX", "Groww"));
        Assert.Null(routing.LastProbe("SENSEX", "Groww"));
        routing.RecordReady("SENSEX", "Upstox");
        Assert.True(routing.IsReady("SENSEX", "Upstox"));
        Assert.False(routing.IsReady("NIFTY", "Upstox"));
    }

    [Fact]
    public void OnlyTheFinalDeliveryMeasurementReceivesCloseGrace()
    {
        var at = At.AddHours(4).AddSeconds(1);
        Assert.True(TradingEngineEvidenceRecorder.InRecordingWindow(at, "latency", "IndexDelivery", "MinuteBoundary"));
        Assert.False(TradingEngineEvidenceRecorder.InRecordingWindow(at, "regular", "SensexSelection", "SelectionCompleted"));
        Assert.False(TradingEngineEvidenceRecorder.InRecordingWindow(at.AddSeconds(5), "latency", "IndexDelivery", "MinuteBoundary"));
        Assert.False(TradingEngineEvidenceRecorder.InRecordingWindow(at.AddDays(5), "latency", "IndexDelivery", "MinuteBoundary"));
    }

    private sealed class EarlyWakeClock : Clock
    {
        internal int Waits;
        // Use the same simulated time for the 100ms budget and wall clock.
        // A busy test runner can otherwise consume the budget in a fake 1ms wait.
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.UtcTicks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (++Waits > 1) Now += dueTime;
            return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
        }
    }

    [Fact]
    public async Task PublicationOneMillisecondEarlySurvivesAnEarlyTimerWithoutTimestampChanges()
    {
        var clock = new EarlyWakeClock();
        var stamp = At.AddMilliseconds(1);
        var frame = NiftyFrame(true, At.AddMinutes(-1), stamp);
        var eligible = await UpstoxIndexStreamCodec.WaitForPublicationAsync(frame, At, clock, default);
        Assert.Equal(2, clock.Waits);
        Assert.Equal(stamp, eligible);
        Assert.Equal(clock.Now, eligible);
    }

    [Theory]
    [InlineData("NIFTY", 2)]
    [InlineData("SENSEX", 3)]
    public void StandbyValidationFinishesWithinReadinessLifetimeAtEachBoundary(string market, int phase)
    {
        var start = At.AddSeconds(phase);
        for (var j = 0; j < 8; j++)
        {
            var finished = start.AddSeconds(j % 2 == 0 ? 2 : 11.5);
            var next = finished + PaperDataContinuityService.NextProbe(market, start, finished);
            Assert.Equal(start.AddSeconds(15), next);
            if (j % 4 == 3)
            {
                var end = NiftyClosedMinuteRefresh.CloseAt(start).AddMinutes(1);
                Assert.InRange(end - finished, TimeSpan.Zero, TimeSpan.FromSeconds(15));
            }
            start = next;
        }
    }

    [Theory]
    [InlineData(1, "whileScoring")]
    [InlineData(-1, "whileScoring")]
    [InlineData(1, "waiting")]
    [InlineData(-1, "waiting")]
    [InlineData(1, "reconnect")]
    [InlineData(-1, "roll")]
    [InlineData(1, "timeout")]
    [InlineData(-1, "cancel")]
    [InlineData(-1, "timeout")]
    [InlineData(1, "cancel")]
    [InlineData(-1, "reconnect")]
    [InlineData(1, "roll")]
    [InlineData(1, "late")]
    [InlineData(-1, "late")]
    [InlineData(1, "expired")]
    [InlineData(-1, "expired")]
    public async Task SensexIncompletePanelWakesOnNewFinalOnly(int side, string scenario)
    {
        var clock = new Clock { Now = At.AddMilliseconds(200) };
        var feed = new SensexContinuationFeed(clock);
        var open = At.AddMinutes(-16);
        var start = At.AddMinutes(-1);
        var bindings = Enumerable.Range(800, 4).Select(k =>
        {
            var strike = k * 100;
            var option = new Instrument(Guid.NewGuid(), "BSE", $"SENSEX{strike}{side}",
                InstrumentSegment.FuturesAndOptions, side > 0 ? InstrumentType.CallOption : InstrumentType.PutOption, open);
            option.UpdateBrokerMetadata(strike.ToString(CultureInfo.InvariantCulture), "BSE-" + option.TradingSymbol,
                new(2026, 12, 10), strike, 20, 5);
            return new SensexContinuationFeed.Binding("BSE_FO|" + option.ExchangeToken, option, side * strike);
        }).ToArray();
        feed.Track(bindings);
        void Publish(int i, DateTimeOffset minute, DateTimeOffset at) =>
            feed.Bar(bindings[i].Key, minute, at, new(100, 105, 90, 103, 180, 250));
        Publish(0, start, At);
        var first = feed.Snapshot(open, 16)!;
        Assert.Null(feed.MissingOptions(start, null));
        Publish(0, start, clock.Now);
        Publish(1, start.AddMinutes(-1), start);
        Publish(1, At, clock.Now);
        var chain = new SensexContinuationFeed.ObservedChain(first);
        Assert.True(chain.TryGetValue(side * 80000, out _));
        Assert.True(chain.TryGetValue(side * 80100, out _));
        Assert.False(chain.TryGetValue(-side * 80100, out _));
        Assert.Equal(side * 80100, Assert.Single(chain.Missing));
        Assert.Equal(side * 80000, Assert.Single(chain.ReadStrikes));
        Assert.Equal(new[] { -80100, 80100 }, chain.UnavailableStrikes);
        Publish(2, start, clock.Now); // An unrelated close during scoring.
        if (scenario == "whileScoring") Publish(1, start, clock.Now);
        if (scenario == "timeout") clock.Now = At.AddSeconds(4);
        if (scenario == "late") clock.Now = At.AddSeconds(2);
        using var cancel = new CancellationTokenSource();
        var pending = feed.NextClosedPanelAsync(first, open, 16, chain.Missing, cancel.Token);
        Publish(3, start, clock.Now);
        if (scenario is not ("whileScoring" or "timeout")) Assert.False(pending.IsCompleted);
        if (scenario == "cancel")
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            return;
        }
        if (scenario == "reconnect") feed.Disconnect();
        if (scenario == "roll")
        {
            feed.Track([bindings[0]]);
            feed.Track(bindings);
        }
        if (scenario == "expired") clock.Now = At.AddSeconds(4);
        if (scenario == "late") clock.Now = At.AddMilliseconds(2430);
        Publish(1, start, clock.Now);
        var next = await pending.WaitAsync(TimeSpan.FromSeconds(1));
        if (scenario is "timeout" or "expired" or "reconnect" or "roll") Assert.Null(next);
        else
        {
            Assert.NotNull(next);
            Assert.False(first.Prices[side * 80100][^1].Valid);
            Assert.True(next.Prices[side * 80100][^1].Liquid);
            var refreshed = new SensexContinuationFeed.ObservedChain(next);
            Assert.True(refreshed.TryGetValue(side * 80100, out _));
            Assert.Empty(refreshed.Missing);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task SensexCloseWakesOnlyWhenLiquidAndExpectedContractIsPresent(int side)
    {
        var clock = new Clock { Now = At.AddMilliseconds(75) };
        var feed = new SensexContinuationFeed(clock);
        var start = At.AddMinutes(-1);
        var series = new[] { side, -side }.Select(s =>
        {
            var type = s == 1 ? InstrumentType.CallOption : InstrumentType.PutOption;
            var option = new Instrument(Guid.NewGuid(), "BSE", "SENSEX80000" + s,
                InstrumentSegment.FuturesAndOptions, type, start);
            option.UpdateBrokerMetadata(s == 1 ? "1" : "2", "BSE-" + option.TradingSymbol, new(2026,12,10), 80000, 20, 5);
            return new SensexContinuationFeed.Binding("BSE_FO|" + option.ExchangeToken, option, s * 80000);
        }).ToArray();
        feed.Track(series);
        var needed = series[0].SignedStrike;
        var signal = feed.MissingOptions(start, needed);
        Assert.NotNull(signal);
        feed.Bar(series[0].Key, start, start.AddSeconds(5), new(100, 110, 90, 109, 150, 320));
        feed.Disconnect();
        Assert.False(signal.IsCompleted);
        Assert.NotNull(feed.MissingOptions(start, null));
        Assert.False(feed.Snapshot(At.AddMinutes(-16), 16)!.Prices[needed][^1].Valid);
        signal = feed.MissingOptions(start, needed);
        Assert.NotNull(signal);
        feed.Bar(series[1].Key, start, At, new(100, 105, 90, 103, 180, 250));
        feed.Bar(series[0].Key, start, At, new(100, 105, 90, 103, 0, 250));
        Assert.False(signal.IsCompleted);
        Assert.Same(signal, feed.MissingOptions(start, needed));
        // The next forming minute arrives first, but is not the requested close.
        clock.Now = At.AddMilliseconds(200);
        feed.Bar(series[0].Key, At, clock.Now, new(103, 107, 100, 105, 1, 700));
        Assert.False(signal.IsCompleted);
        feed.Bar(series[0].Key, start, At.AddMilliseconds(75), new(100, 105, 90, 103, 125, 250));
        await signal.WaitAsync(TimeSpan.FromSeconds(1));
        feed.Disconnect();
        feed.Bar(series[0].Key, start, At.AddMilliseconds(50), new(100, 105, 90, 103, 0, 250));
        Assert.Null(feed.MissingOptions(start, needed));
        Assert.Equal(125, feed.Snapshot(At.AddMinutes(-16), 16)!.Prices[needed][^1].Volume);
        Assert.Equal(320, feed.Snapshot(At.AddMinutes(-16), 16)!.Prices[needed][^1].Oi);
        Assert.NotNull(feed.MissingOptions(At, needed));
    }

    [Fact]
    public async Task SensexFinalLeaderWakesOnceAndAConflictInvalidatesItsClose()
    {
        var clock = new Clock { Now = At.AddMilliseconds(150) };
        var cache = new PeerTurnVolumeCache(clock);
        var start = At.AddMinutes(-1);
        var last = PeerTurnVolumeCache.Keys[^1];
        var signal = cache.MissingCloses(start);
        Assert.NotNull(signal);
        foreach (var key in PeerTurnVolumeCache.Keys.SkipLast(1))
            cache.Print(key, At.AddMilliseconds(-60), 101, At);
        Assert.False(signal.IsCompleted);
        Assert.Same(signal, cache.MissingCloses(start));
        Assert.True(cache.Observe(last, start, 100, At, 101));
        await signal.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Null(cache.MissingCloses(start));
        Assert.All(cache.Closes(At.AddMinutes(-16), 16).Values, prices => Assert.Equal(101, prices[^1]));
        Assert.False(cache.Observe(last, start, 99, At, 101));
        Assert.NotNull(cache.MissingCloses(start));
        Assert.Equal(0, cache.Closes(At.AddMinutes(-16), 16)["bhartiartl"][^1]);
    }

    private sealed class LeaseClock : Clock
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.UtcTicks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Now += dueTime;
            return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(10), Timeout.InfiniteTimeSpan);
        }
    }

    [Fact]
    public async Task ExpiredGrantNeverStartsEitherSocket()
    {
        var clock = new LeaseClock();
        var grant = clock.GetTimestamp();
        clock.Now += LivePriceStreamLease.Lifetime;
        var started = false;
        var released = false;
        await Assert.ThrowsAsync<TimeoutException>(() => LivePriceStreamLease.RunWhileOwnedAsync(
            _ => { started = true; return Task.CompletedTask; }, _ => Task.CompletedTask,
            _ => { released = true; return Task.CompletedTask; }, clock, default, requestedAt: grant));
        Assert.False(started);
        Assert.True(released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenewalFailureStopsSocketsBeforeReleaseAndBeforeExpiry(bool transient)
    {
        var clock = new LeaseClock();
        var grant = clock.GetTimestamp();
        var stopped = false;
        var released = false;
        var calls = 0;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAsync<Azure.RequestFailedException>(() =>
            LivePriceStreamLease.RunWhileOwnedAsync(async token =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { stopped = true; }
            }, _ =>
            {
                calls++;
                throw new Azure.RequestFailedException(transient ? 503 : 412, "lease unavailable");
            }, _ =>
            {
                Assert.True(stopped);
                Assert.True(clock.GetElapsedTime(grant) < LivePriceStreamLease.Lifetime);
                released = true;
                return Task.CompletedTask;
            }, clock, guard.Token));
        Assert.True(released);
        Assert.True(transient ? calls > 1 : calls == 1);
    }

    [Fact]
    public void GrowwCanStartWithoutUpstoxButRespectsRateLimitsAndHosting()
    {
        Assert.True(UpstoxIndexStreamingService.WebsiteEnabled(Config(credential: null), new() { Enabled = true }));
        Assert.False(UpstoxIndexStreamingService.WebsiteEnabled(Config("ReplayRecorder"), new() { Enabled = true }));
        Assert.False(UpstoxIndexStreamingService.WebsiteEnabled(Config(), new() { Enabled = false }));
        Assert.Equal(TimeSpan.FromSeconds(1), GrowwDecisionStream.RetryDelay(new IOException(), 1));
        Assert.Equal(TimeSpan.FromSeconds(30), GrowwDecisionStream.RetryDelay(
            new HttpRequestException("limited", null, System.Net.HttpStatusCode.TooManyRequests), 1));
    }

    [Fact]
    public void MissingGrowwFutureGetsOneEarlyRepairWithoutRemovingNormalRetry()
    {
        var gate = new NiftyClosedMinuteRefresh(4, 50);
        Assert.True(gate.Begin(At.AddMilliseconds(75), "Groww"));
        Assert.False(gate.Begin(At.AddMilliseconds(400), "Groww"));
        Assert.True(gate.Begin(At.AddMilliseconds(425), "Groww", true));
        Assert.False(gate.Begin(At.AddMilliseconds(610), "Groww", true));
        Assert.True(gate.Begin(At.AddMilliseconds(4200), "Groww"));
        Assert.False(gate.Begin(At.AddSeconds(9), "Groww"));
    }

    [Theory]
    [InlineData("separate")]
    [InlineData("noBaseline")]
    [InlineData("volumeGap")]
    [InlineData("priceGap")]
    [InlineData("rollback")]
    [InlineData("partialAfterReset")]
    [InlineData("lateVolume")]
    [InlineData("endGap")]
    [InlineData("duplicateVolume")]
    public void GrowwIndependentFieldsNeedTwoCoveredSeries(string scenario)
    {
        var w = new StreamMinuteWindow(true);
        var start = At.AddMinutes(-1);
        for (int i = -1; i <= 60; i++)
        {
            if (i == 31 && scenario == "partialAfterReset") w.Reset();
            var t = start.AddSeconds(i);
            if (scenario != "priceGap" || i is < 13 or > 18)
                w.AddGroww(t, t, 200 + i, null);
            var v = t.AddMilliseconds(200);
            if (scenario == "noBaseline" && i == -1 ||
                scenario == "volumeGap" && i is >= 21 and <= 28 ||
                scenario == "endGap" && i is >= 56 and < 60 ||
                scenario == "duplicateVolume" && i % 4 != 0 && i != -1) continue;
            w.AddGroww(v, v, null, scenario == "rollback" && i == 30 ? 10 : 1001 + i);
            w.AddGroww(v, v, null, 1001 + i);
        }
        if (scenario == "lateVolume") w.AddGroww(At.AddMilliseconds(-10), At, null, 1090);
        var bar = w.Read(At, At.AddMilliseconds(250));
        if (scenario != "separate") { Assert.Null(bar); return; }
        Assert.NotNull(bar);
        Assert.Equal(200, bar.Open);
        Assert.Equal(259, bar.High);
        Assert.Equal(200, bar.Low);
        Assert.Equal(259, bar.Close);
        Assert.Equal(60, bar.Volume);
        Assert.Equal(At.AddSeconds(-1), bar.Published);
    }

    [Theory]
    [InlineData("matched")]
    [InlineData("differentContract")]
    [InlineData("rebound")]
    [InlineData("differentProvider")]
    [InlineData("differentMinute")]
    [InlineData("zero")]
    [InlineData("duplicate")]
    [InlineData("conflict")]
    [InlineData("invalidPrice")]
    public void GrowwNativeCompletionIsBoundToExactMinuteAndSubscription(string scenario)
    {
        var clock = new Clock { Now = At.AddMilliseconds(80) };
        var (root, future) = NiftyFixture(clock);
        var feed = root.For("Groww");
        feed.Track(future);
        feed.Bind(FutureKey);
        var request = Assert.IsType<NiftyDecisionFeed.GrowwRequest>(feed.MissingFuture(At));
        Assert.Null(root.MissingFuture(At));
        if (scenario == "differentContract") request = request with { Id = Guid.NewGuid() };
        if (scenario == "rebound") feed.BindFuture(FutureKey);
        var start = At.AddMinutes(scenario == "differentMinute" ? -2 : -1);
        var stamp = start.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var row = new GrowwHistoricalCandle(stamp, 100, 105, 99,
            scenario == "invalidPrice" ? 111 : 102, scenario == "zero" ? 0 : 120, null);
        var data = new GrowwHistoricalCandles(scenario == "duplicate" ? [row, row with { Close = 103 }] : [row], null, 1)
            { Source = scenario == "differentProvider" ? "Upstox" : "Groww" };
        Assert.Equal(scenario is "matched" or "conflict", feed.SupplyFuture(request, data));
        if (scenario == "conflict")
        {
            Assert.False(feed.SupplyFuture(request, data with { Candles = [row with { Close = 103 }] }));
            Assert.False(feed.Current(request.Version));
        }
        Assert.Equal(scenario == "matched" ? "missing/native" : "missing/missing", feed.Trace());
        Assert.Equal("missing/missing", root.Trace());
    }
}
