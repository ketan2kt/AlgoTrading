using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task CloseContractPreparationUsesActiveFrontFutureForEachMarket()
    {
        await using var f = await Fixture.CreateAsync();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var day = new DateOnly(2035, 1, 3);
        var close = IndexEntrySession.Start(day).AddHours(1);
        await EntryReadWarmup.PrimeFirstCycleAsync(db, CancellationToken.None);
        await IndexCloseReads.PrimeAsync(db, CancellationToken.None);
        Assert.Empty(db.ChangeTracker.Entries());
        var markets = new[] { TradingMarketCatalog.Nifty, TradingMarketCatalog.Sensex };
        var id = 0;
        foreach (var market in markets)
        {
            var cash = new Instrument(Guid.NewGuid(),market.Exchange,market.UnderlyingSymbol,
                InstrumentSegment.Cash,InstrumentType.Index,close);
            cash.UpdateBrokerMetadata((++id).ToString(System.Globalization.CultureInfo.InvariantCulture),
                market.Exchange + "-" + market.UnderlyingSymbol,null,null,1,5);
            db.Instruments.Add(cash);
            foreach (var (suffix, days) in new[] { ("34DECFUT",-1), ("35FEBFUT",30), ("35JANFUT",0) })
            {
                var contract = new Instrument(Guid.NewGuid(),market.Exchange,market.ExecutionUnderlying + suffix,
                    InstrumentSegment.FuturesAndOptions,InstrumentType.Future,close);
                contract.UpdateBrokerMetadata((++id).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    market.Exchange + "-" + contract.TradingSymbol, day.AddDays(days),null,20,5);
                db.Instruments.Add(contract);
            }
        }
        await db.SaveChangesAsync();
        foreach (var market in markets)
        {
            var task = GrowwSensexFuturesMarketDataService.ReadContractsAsync(db,market,close,CancellationToken.None);
            var pair = await task;
            Assert.NotNull(pair);
            Assert.Equal(market.UnderlyingSymbol,pair.Cash.TradingSymbol);
            Assert.Equal(market.ExecutionUnderlying + "35JANFUT",pair.Future.TradingSymbol);
            Assert.Same(pair,GrowwSensexFuturesMarketDataService.CloseContracts.Ready(task,market,close));
            Assert.Equal(pair.Future.Id, (await IndexCloseReads.FrontAsync(db, market, day, CancellationToken.None))?.Id);
            var rolled = await IndexCloseReads.FrontAsync(db, market, day.AddDays(1), CancellationToken.None);
            Assert.Equal(market.ExecutionUnderlying + "35FEBFUT", rolled?.TradingSymbol);

            var latest = close.AddMinutes(-1);
            foreach (var source in new[] { "Groww", "Upstox" })
            foreach (var instrument in new[] { pair.Cash, pair.Future })
            foreach (var at in new[] { latest, close })
                db.Candles.Add(new Candle(Guid.NewGuid(), instrument.Id, at, 60, 150, 160, 140, 155, 20, source));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            foreach (var source in new[] { "Groww", "Upstox" })
            {
                var rows = market == TradingMarketCatalog.Nifty
                    ? await IndexCloseReads.NiftyAsync(db, pair.Cash.Id, pair.Future.Id, source, 60,
                        IndexEntrySession.Start(day), close.AddMinutes(10), latest, CancellationToken.None)
                    : await IndexCloseReads.SensexFutureAsync(db, pair.Future.Id, source, 60,
                        IndexEntrySession.Start(day), latest, CancellationToken.None);
                Assert.Equal(market == TradingMarketCatalog.Nifty ? 2 : 1, rows.Count);
                Assert.Contains(rows, row => row.InstrumentId == pair.Future.Id);
                Assert.All(rows, row =>
                {
                    Assert.Equal(source, row.Source);
                    Assert.Equal(latest, row.OpenTimeUtc);
                });
                Assert.Empty(db.ChangeTracker.Entries());
            }
        }
    }

    [DockerFact]
    public Task SensexLateFutureCompletesOnlyTheMissingChartPass() => LateFutureAsync(false);

    [DockerFact]
    public Task SensexLateFutureCompletesOnlyTheMissingChartPassAfterStreamCorrection() => LateFutureAsync(true);

    [DockerFact]
    public Task SensexLateFutureCompletesOnlyTheMissingChartPassWithoutNotice() => LateFutureAsync(false, notify: false);

    [DockerFact]
    public Task SensexLateFutureCompletesOnlyTheMissingChartPassAfterEmptyRead() => LateFutureAsync(false, earlyNotice: true);

    [DockerFact]
    public Task SensexLateFutureCompletesOnlyTheMissingChartPassAfterValidatedSwitch() =>
        LateFutureAsync(false, switchProvider: true);

    [DockerFact]
    public Task SensexLateFutureCompletesOnlyTheMissingChartPassOnWarmVolumeStandby() =>
        LateFutureAsync(false, volumeStandby: true);

    [DockerFact]
    public Task SensexLateFutureCompletesOnlyTheMissingChartPassWhenBackupBeatsGuard() =>
        LateFutureAsync(false, volumeStandby: true, beforeGuard: true);

    [DockerFact]
    public Task SensexBoundedInputRechecksHistoryWithoutConsumingTheMinute() =>
        LateFutureAsync(false, stallPrior: true);

    private static async Task LateFutureAsync(bool streamed, bool notify = true, bool earlyNotice = false,
        bool switchProvider = false, bool volumeStandby = false, bool beforeGuard = false, bool stallPrior = false)
    {
        // Outside the packaged recovery forecast so it cannot mask a lost chart wake.
        var day = new DateOnly(2035, 1, 3);
        var start = IndexEntrySession.Start(day);
        var close = start.AddMinutes(30);
        await using var f = await Fixture.CreateAsync();
        f.Clock.Now = close.AddMilliseconds(120);
        var feed = f.Services.GetRequiredService<NiftyDecisionFeed>();
        var radar = f.Services.GetRequiredService<StrategyRadar>();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var spot = new Instrument(Guid.NewGuid(),"BSE","SENSEX",InstrumentSegment.Cash,InstrumentType.Index,start);
        var future = new Instrument(Guid.NewGuid(),"BSE","SENSEX35JANFUT",InstrumentSegment.FuturesAndOptions,
            InstrumentType.Future,start);
        future.UpdateBrokerMetadata("2","BSE-SENSEX35JANFUT",day.AddDays(20),null,20,5);
        db.Instruments.AddRange(spot,future);
        Candle Bar(Guid id, int i, string source = "Groww") => new(Guid.NewGuid(),id,start.AddMinutes(i),60,
            80000,80040,79960,80000,id == spot.Id ? 0 : 100,source);
        for (var i = 0; i < 30; i++)
        {
            if (!streamed || i != 29) db.Candles.Add(Bar(spot.Id,i));
            if (i != 29) db.Candles.Add(Bar(future.Id,i));
        }
        await db.SaveChangesAsync();
        if (streamed)
        {
            var cash = feed.For("Groww");
            for (int i = -1; i < 60; i++)
            {
                var tick = close.AddMinutes(-1).AddSeconds(i);
                f.Clock.Now = tick.AddMilliseconds(25);
                cash.Print(NiftyDecisionFeed.SensexKey, tick, f.Clock.Now,
                    i == 10 ? 80039m : i == 20 ? 79960m : 80000m, null);
            }
            f.Clock.Now = close.AddMilliseconds(92);
            cash.Pulse();
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Task Run() => f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex,limit.Token);
        try
        {
            if (stallPrior)
            {
                f.Stall.Table = "market_paper_positions";
                var first = Run();
                await f.Stall.Began.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var failure = await Assert.ThrowsAsync<EntryReadDeadline.Unavailable>(
                    () => first.WaitAsync(TimeSpan.FromSeconds(4)));
                Assert.Contains("prior entries", failure.Message);
                Assert.Null(radar.Read("sensex", f.Clock.Now));
                Assert.Empty(f.Journal.Records);
            }
            await Run();
        }
        finally { f.Stall.Release.TrySetResult(); }
        Assert.Equal(6, radar.Read("sensex",f.Clock.Now)!.Scanned.Length);
        var calls = f.Lots.ReadCount;
        feed.SensexFutureStored("Upstox",future.Id,close);
        feed.SensexFutureStored("Groww", Guid.NewGuid(), close);
        await Run();
        Assert.Equal(calls,f.Lots.ReadCount);
        if (earlyNotice)
        {
            feed.SensexFutureStored("Groww", future.Id, close);
            await Run();
            Assert.Equal(6, radar.Read("sensex",f.Clock.Now)!.Scanned.Length);
            Assert.Equal(++calls, f.Lots.ReadCount);
            await Run();
            Assert.Equal(calls, f.Lots.ReadCount);
        }
        f.Clock.Now = streamed ? close.AddMilliseconds(518) : close.AddSeconds(3);
        if (volumeStandby)
        {
            var routes = f.Services.GetRequiredService<PaperDataSource>();
            await routes.InitializeAsync(limit.Token);
            f.Clock.Now = close.AddMilliseconds(beforeGuard ? 413 : 660);
            for (var i = 0; i < 30; i++)
            {
                db.Candles.Add(Bar(spot.Id, i, "Upstox"));
                db.Candles.Add(Bar(future.Id, i, "Upstox"));
            }
            await db.SaveChangesAsync(limit.Token);
            feed.SensexFutureStored("Upstox", future.Id, close);
            await Run();
            Assert.Equal("Groww", routes.GetSource("sensex"));
            feed.ObserveBar(NiftyDecisionFeed.SensexKey, close.AddMinutes(-1), close, 80000,80040,79960,80000,0);
            feed.ObserveBar(NiftyDecisionFeed.SensexKey, close.AddMinutes(-1), f.Clock.Now, 80000,80040,79960,80000,0);
            routes.RecordReady("SENSEX", "Upstox");
            if (beforeGuard)
            {
                feed.SensexStored("Groww", close);
                await feed.WaitSensexAsync(limit.Token);
                await Run();
                Assert.Equal("Groww", routes.GetSource("sensex"));
                var wake = feed.WaitSensexAsync(limit.Token).AsTask();
                feed.WakeStandby(close);
                Assert.False(wake.IsCompleted);
                f.Clock.Now = close.AddMilliseconds(450);
                feed.WakeStandby(close);
                Assert.True(await wake.WaitAsync(TimeSpan.FromSeconds(2), limit.Token));
            }
            await Run();
            Assert.Equal("Upstox", routes.GetSource("sensex"));
            Assert.Equal("Groww", routes.GetSource("nifty"));
            Assert.Equal(13, radar.Read("sensex", f.Clock.Now)!.Scanned.Distinct().Count());
            await Run();
            Assert.Equal(1, await db.MarketStrategyAudits.CountAsync(a => a.Outcome == "SensexSetupLifecycle"));
            Assert.False(await db.MarketPaperPositions.AnyAsync());
            return;
        }
        if (switchProvider)
        {
            var routes = f.Services.GetRequiredService<PaperDataSource>();
            await routes.UseBackupAsync("sensex", limit.Token);
            feed.SensexFutureStored("Groww", future.Id, close);
            await Run();
            Assert.Equal(6, radar.Read("sensex", f.Clock.Now)!.Scanned.Length);
            for (var i = 0; i < 30; i++) db.Candles.Add(Bar(future.Id, i, "Upstox"));
            await db.SaveChangesAsync(limit.Token);
            feed.SensexFutureStored("Upstox", future.Id, close);
            await Run();
            Assert.Equal(6, radar.Read("sensex", f.Clock.Now)!.Scanned.Length);
            for (var i = 0; i < 30; i++) db.Candles.Add(Bar(spot.Id, i, "Upstox"));
            await db.SaveChangesAsync(limit.Token);
            f.Clock.Now = close.AddSeconds(8);
            await Run();
            Assert.Equal(13, radar.Read("sensex", f.Clock.Now)!.Scanned.Distinct().Count());
            await Run();
            Assert.Equal(1, await db.MarketStrategyAudits.CountAsync(a => a.Outcome == "SensexSetupLifecycle"));
            Assert.False(await db.MarketPaperPositions.AnyAsync());
            return;
        }
        if (streamed) db.Candles.Add(Bar(spot.Id,29)); // Same close, native high 80040 vs sampled 80039.
        db.Candles.Add(Bar(future.Id,29));
        await db.SaveChangesAsync();
        if (notify) feed.SensexFutureStored("Groww",future.Id,close);
        if (earlyNotice) f.Clock.Now = close.AddSeconds(5);
        await Run();
        Assert.Equal(13,radar.Read("sensex",f.Clock.Now)!.Scanned.Distinct().Count());
        await Run();
        Assert.Equal(calls+1,f.Lots.ReadCount);
        Assert.Equal(1,await db.MarketStrategyAudits.CountAsync(a => a.Outcome == "SensexSetupLifecycle"));
        Assert.Empty(await DailyEngineHealthReader.Query(db, start, close.AddMinutes(1), ["sensex"]).ToListAsync());
        Assert.False(await db.MarketPaperPositions.AnyAsync());
    }

    [DockerFact]
    public async Task SensexVolumeReviewAnnotatesOnlyUnrecoveredMinutesInDailyAnalysis()
    {
        await using var f = await Fixture.CreateAsync();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var close = new DateTimeOffset(2026,12,30,7,9,0,TimeSpan.Zero);
        var statuses = new[] { "Zero", "Positive", "Unresolved", "Disagreement", "Zero" };
        for (var i = 0; i < statuses.Length; i++)
        {
            var end = close.AddMinutes(i);
            void Scan(string status, int ms) => db.SystemEvents.Add(new(Guid.NewGuid(), "Information",
                "EngineEvidence.sensex.regular", "Scan", end.AddMilliseconds(ms),
                System.Text.Json.JsonSerializer.Serialize(new { phase = "ChartScan", status })));
            Scan("ChartFuturesPending", 511);
            if (i == 4)
            {
                Scan("ChartFuturesRecovered", 634);
                db.SystemEvents.Add(new(Guid.NewGuid(), "Information", "EngineEvidence.sensex.regular", "Scan",
                    end.AddSeconds(61), System.Text.Json.JsonSerializer.Serialize(new { phase = "ChartScan",
                        status = "ChartFuturesPending", evidence = new { close = end } })));
            }
            db.SystemEvents.Add(new(Guid.NewGuid(), "Information", "EngineEvidence.sensex.latency",
                "Publication check", end.AddSeconds(72), System.Text.Json.JsonSerializer.Serialize(new {
                    phase = "SensexVolume", status = "PublicationCheck",
                    evidence = new { previousMinute = new { Close = end, Status = statuses[i] } }
                })));
        }
        await db.SaveChangesAsync();
        var buckets = await DailyEngineHealthReader.Query(db, close, close.AddMinutes(7), ["sensex"]).ToListAsync();
        var report = DailyEngineHealthReader.Build("sensex", buckets, [], null);
        Assert.Equal(5, report.Observations);
        Assert.Equal(close, report.Issues[0].FirstAtUtc);
        Assert.Collection(report.Issues,
            i => Assert.Equal("ChartFuturesZeroVolume", i.Code),
            i => Assert.Equal("ChartFuturesLateVolume", i.Code),
            i => Assert.Equal("ChartFuturesPending", i.Code),
            i => Assert.Equal("ChartFuturesDisagreement", i.Code),
            i => Assert.Equal("ChartFuturesRecovered", i.Code));
        Assert.Empty(DailyEngineHealthReader.Build("nifty", buckets, [], null).Issues);
    }

    [DockerFact]
    public async Task SensexCloseRejectsWrongSourceOrMinuteAndRecoversAfterAStalledRead()
    {
        var now = IndexEntrySession.Start(new DateOnly(2026, 12, 18)).AddMinutes(30).AddSeconds(4);
        var blocked = new TaskCompletionSource<GrowwHistoricalCandles>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var history = new GrowwHistoricalCandles([
            new("2026-12-18T09:44:00", 80000, 80020, 79980, 80005, 0, null)], 80005, 1);
        Task<GrowwHistoricalCandles> Read(GrowwHistoricalCandleRequest request, CancellationToken token) =>
            (++requests) switch
            {
                1 => Task.FromResult(history with { Source = "Upstox" }),
                2 => Task.FromResult(new GrowwHistoricalCandles([
                    new("2026-12-18T09:45:00", 81000, 81020, 80980, 81005, 0, null)], 81005, 1)),
                3 => blocked.Task, // Deliberately ignore the gateway cancellation token.
                _ => Task.FromResult(history)
            };
        await using var f = await Fixture.CreateAsync(history: Read);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var cash = new Instrument(Guid.NewGuid(), "BSE", "SENSEX", InstrumentSegment.Cash, InstrumentType.Index, now);
        cash.UpdateBrokerMetadata("1", "BSE-SENSEX", null, null, 1, 5);
        db.Instruments.Add(cash);
        await db.SaveChangesAsync();
        f.Clock.Now = now;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        Task<Candle?> Repair() => f.Markets.RecoverSensexCloseAsync(db, cash, "Groww", f.Clock.Now, deadline.Token);
        Assert.Null(await Repair());
        Assert.Null(await Repair());
        Assert.Null(await Repair());
        blocked.SetResult(history);
        Assert.False(await db.Candles.AnyAsync());
        f.Clock.Now = now.AddSeconds(6);
        var current = Assert.IsType<Candle>(await Repair());
        Assert.Equal(80005, current.Close);
        Assert.Equal(current.Id, (await Repair())?.Id);
        Assert.Equal(4, requests);
        Assert.Equal(1, await db.Candles.CountAsync());
    }

    [DockerFact]
    public Task SensexRestoresBothDirectionsAfterPreDecisionWriteTimeout() =>
        CheckRecoveryAsync([(1, "failedSave"), (-1, "failedSave")]);

    [DockerFact]
    public async Task SensexRecoveryWaitsForComparisonBarsOnBothSides()
    {
        foreach (var lots in new[] { 5, 10 })
            await CheckRecoveryAsync([(1, "waitComparison"), (-1, "waitComparison")], lots);
    }

    [DockerFact]
    public async Task SensexStartupRebuildsBothDirectionsAndResumesAfterMissingLeader()
    {
        foreach (var lots in new[] {5,10})
            await CheckRecoveryAsync([(1,"restartStrip"),(-1,"restartStrip")],lots);
    }

    [DockerFact]
    public Task SensexRecoveryCreatesOnlyTheReboundedContractInTheRegularLedger() =>
        CheckRecoveryAsync(new[]
            { (1, "regular"), (-1, "regular"), (1, "noPrior"), (-1, "replace"),
              (1, "late"), (-1, "late"), (-1, "between"), (1, "between"),
              (1, "quote"), (-1, "quote"), (1, "final"), (-1, "final"), (1, "peer"),
              (-1, "disconnect"), (1, "expired"), (-1, "missingContext"),
              (1, "firstSelected"), (-1, "firstSelected"), (1, "firstSame"), (1, "firstSwitch"), (1, "firstExpired"),
              (1, "secondRebound"), (-1, "secondRebound"),
              (-1, "firstSwitch"), (-1, "firstExpired"), (-1, "firstSame"),
              (1, "waitStrike"), (-1, "waitStrike"), (1, "waitPeer"), (-1, "waitPeer"),
        (1, "waitCash"), (-1, "waitCash"), (1, "waitLeaders"), (-1, "waitLeaders"),
        (1, "waitOrigin"), (-1, "waitOrigin"), (1, "kill"), (-1, "kill"),
        (1, "waitPreferred"), (-1, "waitPreferred"),
        (1, "killDuringWatch"), (-1, "killDuringWatch") });

    [DockerFact]
    public async Task SensexEntriesReserveOnlyTheirOwnContract()
    {
        foreach (var lots in new[] { 5, 10 })
            await CheckRecoveryAsync([(1, "existingSame"), (-1, "existingSame"),
                (1, "existingDifferent"), (-1, "existingDifferent")], lots);
    }

    [DockerFact]
    public Task SensexDecisionClockIncludesConfirmationAndBrokerFill() =>
        CheckRecoveryAsync([(1, "regular")], clockRoute: "Groww");

    [DockerFact]
    public Task SensexUpstoxDecisionClockIncludesConfirmationAndBrokerFill() =>
        CheckRecoveryAsync([(-1, "regular")], clockRoute: "Upstox");

    private static async Task CheckRecoveryAsync((int Side, string Scenario)[] scenarios, int lots = 10, string? clockRoute = null)
    {
        foreach (var (side, scenario) in scenarios)
        {
            var awaitingStrike = scenario is "waitOrigin" or "waitPreferred" or "waitComparison";
            var firstSame = scenario is "waitOrigin" or "waitPreferred" or "firstSame" or "kill" or "killDuringWatch";
            var includePrevious = scenario != "noPrior";
            var replace = scenario == "replace";
            var delayed = scenario == "late";
            var switchFeeds = scenario is "between" or "final" or "peer" or "disconnect" or "expired"
                or "quote" or "missingContext";
            var day = new DateOnly(2026,12,18);
            var open = IndexEntrySession.Start(day);
            var now = open.AddMinutes(30);
            var reads = 0;
            Task<GrowwHistoricalCandles> Repair(GrowwHistoricalCandleRequest request, CancellationToken token)
            {
                if (request.Segment == "FNO") return Task.FromResult(new GrowwHistoricalCandles([], 0, 1));
                Assert.Equal("BSE-SENSEX", request.GrowwSymbol);
                Assert.True(delayed);
                Assert.Equal(now.AddMinutes(-1), request.StartUtc);
                Assert.Equal(now, request.EndUtc);
                reads++;
                decimal idx = 80000 + side * 25;
                return Task.FromResult(new GrowwHistoricalCandles([
                    new("2026-12-18T09:44:00", idx-5*side, idx+17, idx-17, idx, 0, null),
                    new("2026-12-18T09:45:00", 90000, 90001, 89999, 90000, 0, null)], idx, 1));
            }
            await using var f = await Fixture.CreateAsync(history: Repair);
            f.Lots.Read = _ => Task.FromResult(new TradingLotConfiguration(lots, lots));
            var route = f.Services.GetRequiredService<PaperDataSource>();
            await using var scope = f.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var feed = scope.ServiceProvider.GetRequiredService<SensexContinuationFeed>();
            var leaders = scope.ServiceProvider.GetRequiredService<PeerTurnVolumeCache>();
            var cash = new Instrument(Guid.NewGuid(), "BSE", "SENSEX", InstrumentSegment.Cash, InstrumentType.Index, open);
            if (delayed) cash.UpdateBrokerMetadata("1", "BSE-SENSEX", null, null, 1, 5);
            var peer = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, open);
            db.Instruments.AddRange(cash, peer);
            if (includePrevious)
                db.Candles.Add(new(Guid.NewGuid(), cash.Id, open.AddDays(-1), 60,
                    79200m, 81000m, 78200m, 80000m-side*300, 0, "Groww"));
            var bindings = Enumerable.Range(795,11).Select(k =>
            {
                var type = side == 1 ? InstrumentType.CallOption : InstrumentType.PutOption;
                var symbol = $"SENSEX26DEC{k}00" + (side == 1 ? "CE" : "PE");
                var instrument = new Instrument(Guid.NewGuid(), "BSE", symbol, InstrumentSegment.FuturesAndOptions, type, open);
                instrument.UpdateBrokerMetadata($"{k}", "BSE-" + symbol, day.AddDays(2), k * 100, 20, 5);
                db.Instruments.Add(instrument);
                return new SensexContinuationFeed.Binding($"BSE_FO|{k}", instrument, side * k * 100);
            }).ToArray();
            feed.Track(bindings);
            var restore = bindings.ToDictionary(b => b.Key, _ => new List<GrowwHistoricalCandle>());
            for (var i = 0; i < 30; i++)
            {
                var stamp = open.AddMinutes(i);
                decimal index = 80000 + side * (25 + (i-29)*5);
                if (!delayed || i != 29)
                    if (i != 15 || scenario != "waitCash")
                        db.Candles.Add(new(Guid.NewGuid(), cash.Id, stamp, 60, index-5*side, index+17, index-17, index, 0, "Groww"));
                db.Candles.Add(new(Guid.NewGuid(), peer.Id, stamp, 60, index/3, index/3+1, index/3-1, index/3, 0, "Groww"));
                f.Clock.Now = stamp.AddMinutes(1);
                if (scenario == "restartStrip")
                {
                    var request = leaders.RequestMissing(f.Clock.Now,true)!;
                    foreach (var key in request.Missing)
                        if (i != 29 || key != PeerTurnVolumeCache.Keys[^1]) leaders.Supply(request,key,index/3);
                }
                else foreach (var key in PeerTurnVolumeCache.Keys)
                    Assert.True(leaders.Observe(key, stamp, 1000, f.Clock.Now, index/3));
                foreach (var b in bindings)
                {
                    var c = 1500 + (i-29)*6 + (80000-Math.Abs(b.SignedStrike))*side/2;
                    if (b.SignedStrike == side * 80000 - 400) c -= 10;
                    var volume = b.SignedStrike > side * 80000 ? 150 : 1400;
                    if (scenario == "restartStrip" && i < 29)
                    {
                        restore[b.Key].Add(new(stamp.ToOffset(TimeSpan.FromMinutes(330))
                            .ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                            c-1,c+10,c-10,c,volume,12000));
                        continue;
                    }
                if ((firstSame || side < 0 && scenario is ("firstSwitch" or "firstExpired"))
                        && b.SignedStrike != side*80000-300) volume = 150;
                    feed.Bar(b.Key, stamp, stamp.AddSeconds(59), new(c-1, c+10, c-10, c, volume, 12000));
                if (scenario == "waitOrigin" && i == 29 && b.SignedStrike == side*80000-100) continue;
                    if (scenario == "waitPreferred" && i == 29 && b.SignedStrike == side*80000-300) continue;
                    if (scenario == "waitComparison" && i == 29 && b.SignedStrike == side*80000-200) continue;
                feed.Bar(b.Key, stamp, stamp.AddMinutes(1), new(c-1, c+10, c-10, c, volume, 12000));
                }
            }
            await db.SaveChangesAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (scenario == "restartStrip")
            {
                var seeds = feed.MissingHistory(open,now);
                Assert.Equal(bindings.Length,seeds.Length);
                foreach (var seed in seeds) Assert.Equal(19,feed.Restore(seed,open,restore[seed.Contract.Key]));
                f.Clock.Now = now.AddMilliseconds(1050);
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex,deadline.Token);
                Assert.False(await db.MarketPaperPositions.AnyAsync());
                var last = leaders.RequestMissing(now,true)!;
                leaders.Supply(last,Assert.Single(last.Missing),(80000m+side*25)/3);
            }
            if (scenario == "failedSave")
            {
                f.Fault.Outcome = "SensexSetupLifecycle";
                await Assert.ThrowsAsync<TimeoutException>(() =>
                    f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token));
                Assert.Null(f.Fault.Outcome);
                Assert.Empty(await db.MarketPaperPositions.ToListAsync());
            }
            if (scenario == "waitCash")
            {
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                decimal missing = 80000 - side * 45;
                db.Candles.Add(new(Guid.NewGuid(), cash.Id, open.AddMinutes(15), 60,
                    missing-5*side, missing+17, missing-17, missing, 0, "Groww"));
                await db.SaveChangesAsync();
            }
            if (delayed)
            {
                f.Clock.Now = now.AddMilliseconds(1721);
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                Assert.Equal(0, reads);
            }
            var target = bindings.Single(b => b.SignedStrike == side*80000-300);
            var selected = bindings.Single(b => b.SignedStrike == side*80000-200);
            var earlySwitch = scenario is "firstSwitch" or "firstExpired";
            var newStrike = scenario is "firstSelected" or "secondRebound" ||
                (earlySwitch || scenario == "waitComparison") && side == 1;
            if (awaitingStrike)
            {
                f.Clock.Now = now.AddSeconds(5);
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                Assert.False(await db.MarketPaperPositions.AnyAsync());
                var origin = bindings.Single(b => b.SignedStrike == side*80000-100);
                if (scenario == "waitComparison")
                    feed.Bar(selected.Key, now.AddMinutes(-1), f.Clock.Now, new(1599,1610,1590,1600,1400,12000));
                else if (scenario == "waitPreferred")
                    feed.Bar(target.Key, now.AddMinutes(-1), f.Clock.Now, new(1649,1660,1640,1650,1400,12000));
                else feed.Bar(origin.Key, now.AddMinutes(-1), f.Clock.Now, new(1549,1560,1540,1550,150,12000));
            }
            if (!firstSame && !(side < 0 && earlySwitch))
            {
                // The selected contract may cross before the signal at 1200ms.
                // Only a new, independent post-signal recovery is actionable.
                (int Ms, decimal Price)[] prints = scenario == "secondRebound"
                    ? [(110,1600m), (620,1594m), (950,1597m), (1220,1600m), (1250,1594m), (1300,1597m)]
                    : [(110,1600m), (620,1594m), (newStrike ? 1300 : 950,1597m)];
                foreach (var (ms, price) in prints)
                {
                    var at = now.AddMilliseconds(ms + (awaitingStrike ? 5000 : delayed ? 2521 : 0));
                    feed.Print(selected.Key, at, at, new(price,at.ToUnixTimeMilliseconds(),price-.05m,200,
                        price+.05m,200,30000,12000,null) { Source = "Upstox", ObservedAtUtc = at });
                }
            }
            foreach (var (ms, price) in new[] { (100,1650m), (700,1644m), (1200,1647m) })
            {
                var at = f.Clock.Now = now.AddMilliseconds(ms + (awaitingStrike ? 5000 : delayed ? 2521 : 0));
                feed.Print(target.Key, at, at, new(price,at.ToUnixTimeMilliseconds(),price-.05m,200,
                    price+.05m,200,30000,12000,null) { Source = "Upstox", ObservedAtUtc = at });
            }
            if (newStrike) f.Clock.Now = now.AddMilliseconds(awaitingStrike ? 6300 : 1300);
            // After the watcher consumes all queued prints, advance the frozen
            // fixture clock to the real expiry of an unfilled first opportunity.
            // No advance for a pending quote, missing input, or next-minute watch.
            if (!firstSame && !earlySwitch && !newStrike)
                f.Clock.BeforeTimer = () =>
                {
                    if (feed.DisplayWatch(f.Clock.Now) is not { Stage: "Rebound" } watch ||
                        watch.StartUtc != now) return;
                    f.Clock.BeforeTimer = null;
                    f.Clock.Now = now.AddMinutes(1);
                };
            if (scenario is "kill" or "killDuringWatch")
            {
                Task? running = null;
                if (scenario == "killDuringWatch")
                {
                    f.Lots.BlockedCall = 2;
                    running = f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                    await f.Lots.Started.Task.WaitAsync(deadline.Token);
                }
                await new EfPaperKillSwitchService(db, f.Clock).SetAsync(true, "test", "test", deadline.Token);
                f.Lots.Release.TrySetResult();
                if (running != null) await running;
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                Assert.False(await db.MarketPaperPositions.AnyAsync());
                continue;
            }
            if (earlySwitch)
            {
                foreach (var row in await db.Candles.AsNoTracking().ToListAsync())
                    db.Candles.Add(new(Guid.NewGuid(), row.InstrumentId, row.OpenTimeUtc, 60,
                        row.Open, row.High, row.Low, row.Close, row.Volume, "Upstox"));
                await db.SaveChangesAsync();
                f.Lots.BlockedCall = 2;
                var running = f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                await f.Lots.Started.Task.WaitAsync(deadline.Token);
                await route.UseBackupAsync("sensex", deadline.Token);
                if (scenario == "firstExpired") f.Clock.Now = now.AddSeconds(5);
                f.Lots.Release.SetResult();
                await running;
                Assert.Equal(1, await db.MarketStrategyAudits.CountAsync(a => a.Outcome == "RecoveryFeedRecheck"));
                if (scenario == "firstExpired")
                {
                    Assert.False(await db.MarketPaperPositions.AnyAsync());
                    continue;
                }
            }
            await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
            if (newStrike || earlySwitch || firstSame)
            {
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                var opened = await db.MarketPaperPositions.SingleAsync();
                Assert.Equal((newStrike ? selected : target).Instrument.Id, opened.ExecutionInstrumentId);
                Assert.Equal(newStrike ? 1597.05m : 1647.05m, opened.EntryPrice);
                if (scenario == "secondRebound") Assert.True(opened.OpenedAtUtc >= now.AddMilliseconds(1300));
                Assert.Equal(SensexContinuationEngine.Strategy, opened.Strategy);
                Assert.True(opened.OpenedAtUtc < now.AddMinutes(1));
                continue;
            }
            Assert.Equal(delayed ? 1 : 0, reads);
            Assert.False(await db.Candles.AnyAsync(c => c.InstrumentId == cash.Id && c.OpenTimeUtc >= now));
            Assert.False(await db.MarketPaperPositions.AnyAsync());
            if (includePrevious)
            {
                Assert.True(await db.MarketStrategyAudits.AnyAsync(a => a.Outcome == "RecoverySignalObserved"));
                decimal index = 80000 + side * 30;
                db.Candles.Add(new(Guid.NewGuid(), cash.Id, now, 60, index-5*side, index+17, index-17, index, 0, "Groww"));
                if (scenario != "waitPeer")
                    db.Candles.Add(new(Guid.NewGuid(), peer.Id, now, 60, index/3, index/3+1, index/3-1, index/3, 0, "Groww"));
                await db.SaveChangesAsync();
                if (switchFeeds)
                {
                    foreach (var row in await db.Candles.AsNoTracking().ToListAsync())
                    {
                        if (scenario == "missingContext" && row.OpenTimeUtc < open) continue;
                        db.Candles.Add(new(Guid.NewGuid(), row.InstrumentId, row.OpenTimeUtc, 60,
                            row.Open, row.High, row.Low, row.Close, row.Volume, "Upstox"));
                    }
                    await db.SaveChangesAsync();
                    if (scenario is "between" or "disconnect")
                        await route.UseBackupAsync("sensex", deadline.Token);
                    if (scenario == "peer") await route.UseBackupAsync("nifty", deadline.Token);
                    if (scenario == "disconnect") feed.Disconnect();
                }
                f.Clock.Now = now.AddMinutes(1);
                if (scenario is "waitStrike" or "waitPeer" or "waitLeaders")
                {
                    f.Clock.Now = now.AddMinutes(1).AddSeconds(5);
                    if (scenario != "waitLeaders")
                        foreach (var key in PeerTurnVolumeCache.Keys)
                            Assert.True(leaders.Observe(key, now, 1000, f.Clock.Now, index/3));
                    var closeKey = scenario == "waitStrike" ? target.Key : selected.Key;
                    feed.Bar(closeKey, now, now.AddMinutes(1), new(1600,1610,1590,1600,1400,12000));
                    await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                    Assert.False(await db.MarketPaperPositions.AnyAsync());
                    if (scenario == "waitPeer")
                    {
                        db.Candles.Add(new(Guid.NewGuid(), peer.Id, now, 60, index/3, index/3+1, index/3-1, index/3, 0, "Groww"));
                        await db.SaveChangesAsync();
                    }
                    delayed = true;
                }
                if (scenario is not ("waitStrike" or "waitPeer"))
                foreach (var key in PeerTurnVolumeCache.Keys)
                    Assert.True(leaders.Observe(key, now, 1000, f.Clock.Now, index/3));
                target = bindings.Single(b => b.SignedStrike == side * 80000 - 200);
                if (scenario is "existingSame" or "existingDifferent")
                {
                    // Occupy the confirmed strike or the *original* one before the switch.
                    var active = scenario == "existingSame" ? target :
                        bindings.Single(b => b.SignedStrike == side * 80000 - 300);
                    db.MarketPaperPositions.Add(new(Guid.NewGuid(), "sensex", cash.Id, active.Instrument.Id,
                        "Existing strategy", Direction.Buy, 20 * lots, 1510, 1480, 1570, now.AddSeconds(-20)));
                    await db.SaveChangesAsync();
                }
                // An ordinary refresh retains the series. Losing just the selected key
                // and restoring it must not allow a stale signal to buy that contract.
                if (replace) feed.Track(bindings.Where(b => b.Key != target.Key));
                feed.Track(bindings.Select(b => b with { }));
                feed.Bar(target.Key, now, now.AddMinutes(1), new(1600,1610,1590,1600,1400,12000));
                Task? checking = null;
                if (scenario is "quote" or "missingContext")
                {
                    // The old route has accepted the entry minute. Switch cash
                    // providers before the independent option socket rebounds.
                    checking = f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                    while (!await db.MarketStrategyAudits.AnyAsync(a => a.CandleTimeUtc == now &&
                        a.Outcome.StartsWith("OptionOpenInterest"), deadline.Token))
                        await Task.Delay(20, deadline.Token);
                    await route.UseBackupAsync("sensex", deadline.Token);
                }
                foreach (var (ms, price) in new[] { (100,1600m), (700,1594m), (1200,1597m) })
                {
                    var at = f.Clock.Now = now.AddMinutes(1).AddMilliseconds(ms + (delayed ? 21000 : 0));
                    feed.Print(target.Key, at, at, new(price,at.ToUnixTimeMilliseconds(),price-.05m,200,
                        price+.05m,200,30000,12000,null) { Source = "Upstox", ObservedAtUtc = at });
                }
                if (checking != null) await checking;
            }
            if (scenario is "final" or "expired")
            {
                f.Lots.BlockedCall = 3; // Signal, entry, then final lot/risk revalidation.
                var pending = f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
                await f.Lots.Started.Task.WaitAsync(deadline.Token);
                await route.UseBackupAsync("sensex", deadline.Token);
                if (scenario == "expired") f.Clock.Now = now.AddMinutes(2);
                f.Lots.Release.SetResult();
                await pending;
            }
            if (clockRoute != null)
                await FeedIndependentLiveEntryTests.MeasureDecisionAsync(db, f.Clock.Now, "SENSEX", clockRoute,
                    f.Wake, 1597.05m, () => f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token));
            for (var i = 0; i < 2 && scenario != "expired"; i++)
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
            var positions = await db.MarketPaperPositions.AsNoTracking().ToListAsync();
            var outcomes = await db.MarketStrategyAudits.Select(a => a.Outcome).ToListAsync();
            if (scenario is "existingSame" or "existingDifferent")
            {
                Assert.Equal(scenario == "existingSame" ? 1 : 2, positions.Count);
                Assert.Single(positions, p => p.ExecutionInstrumentId == target.Instrument.Id);
                Assert.All(positions, p => Assert.Equal(20 * lots, p.Quantity));
                if (scenario == "existingSame")
                {
                    Assert.Contains("DuplicateActiveContract", outcomes);
                    Assert.DoesNotContain("PaperPositionOpened", outcomes);
                    continue;
                }
                positions.RemoveAll(p => p.Strategy == "Existing strategy");
            }
            if (replace || scenario is "expired" or "disconnect")
            {
                Assert.Empty(positions);
                Assert.DoesNotContain("PaperPositionOpened", outcomes);
                continue;
            }
            if (!includePrevious || scenario == "missingContext")
            {
                Assert.Empty(positions);
                Assert.Contains("MarketLocationRejected", outcomes);
                continue;
            }
            Assert.True(positions.Count > 0, $"{scenario} {side}: " + string.Join(", ", outcomes));
            if (scenario is "final" or "quote") Assert.Single(outcomes, o => o == "RecoveryFeedRecheck");
            var p = Assert.Single(positions);
            Assert.Equal(20 * lots, p.Quantity);
            Assert.Equal(SensexContinuationEngine.Strategy, p.Strategy);
            Assert.Equal(target.Instrument.Id, p.ExecutionInstrumentId);
            Assert.Equal(1597.05m, p.EntryPrice);
            Assert.Contains("TradeResearchLink:v2", outcomes);
            Assert.Contains("PaperPositionOpened", outcomes);
        }
    }
}
