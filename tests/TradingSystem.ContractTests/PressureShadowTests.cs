using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class PressureShadowTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 11, 4, 30, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = End.AddSeconds(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static StrategyPriceBar[] Bars(bool call)
    {
        StrategyPriceBar Bar(int back, int open, int high, int low, int close) => call
            ? new(End.AddMinutes(-back), open, high, low, close)
            : new(End.AddMinutes(-back), 200 - open, 200 - low, 200 - high, 200 - close);
        return [Bar(6, 90, 95, 89, 94), Bar(5, 94, 99, 92, 98), Bar(4, 98, 104, 97, 102),
            Bar(3, 102, 110, 99, 109), Bar(2, 109, 109, 99, 100), Bar(1, 100, 107, 99, 106)];
    }

    private static PressureWindow Frame(bool call) => new("Upstox", "FUT", End, End.AddSeconds(-1),
        call ? 65 : 35, call ? 35 : 65, call ? 54 : 46, 50, 25, 90, 1, "High");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SymmetricPullbacksNeedPressureTurnPriceAndContiguousHistory(bool call)
    {
        var bars = Bars(call);
        var frame = Frame(call);
        var direction = call ? Direction.Buy : Direction.Sell;
        PressureOpinion Test(PressureWindow f) => PressureShadowPolicy.Evaluate(bars, End, null, f);
        Assert.Equal(new PressureOpinion("Early", "PullbackTurn", direction), Test(frame));
        Assert.Equal("Confirm", PressureShadowPolicy.Evaluate(bars, End, direction, frame).Action);
        Assert.Equal("Watch", Test(frame with { Flips = 3 }).Action);
        Assert.Equal("Neutral", Test(frame with { FifteenMinuteBuy = call ? 25 : 75 }).Action);
        Assert.Equal("Neutral", Test(frame with { PreviousBuy = frame.Buy }).Action);
        Assert.Equal("Unrated", Test(frame with { Provider = "Groww" }).Action);
        Assert.Equal("Unrated", Test(frame with { LastUtc = End.AddSeconds(-9) }).Action);
        Assert.Equal("Unrated", Test(frame with { CoveragePercent = 39 }).Action);
        bars[^1] = bars[^1] with { Close = bars[^1].Open };
        Assert.Equal("Neutral", Test(frame).Action);
        bars[^1] = bars[^1] with { OpenTimeUtc = End };
        Assert.Equal("Unrated", Test(frame).Action);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectionIsNotTheSameAsAConfirmedBreakout(bool call)
    {
        var bars = Bars(call);
        var side = call ? Direction.Buy : Direction.Sell;
        PressureOpinion Test(PressureWindow f) => PressureShadowPolicy.Evaluate(bars, End, side, f);
        bars[^1] = call ? new(End.AddMinutes(-1), 102, 112, 99, 100)
            : new(End.AddMinutes(-1), 98, 101, 88, 100);
        Assert.Equal(new PressureOpinion("Wait", "AbsorbedAtExtreme", side), Test(Frame(call)));
        Assert.Equal(new PressureOpinion("Wait", "PressureReversed", side), Test(Frame(!call)));
        bars[^1] = bars[^1] with { Close = call ? 111 : 89 };
        Assert.Equal(new PressureOpinion("Confirm", "Breakout", side), Test(Frame(call)));
        Assert.Equal("Watch", Test(Frame(!call)).Action);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void ClosedWindowSurvivesRolloverButNeverBorrowsFutureTicksOrOtherSources(string market)
    {
        var clock = new Clock();
        var cache = new WorkspaceFuturesPressureCache(clock);
        void Tick(int i, string provider, int cumulative, DateTimeOffset? received = null)
        {
            var at = End.AddSeconds(i);
            cache.Observe(market, market + "FUT", provider, received ?? at, at,
                i is >= -120 and < -60 ? 99 : 101, cumulative, provider == "Groww" ? null : 1, at, 99, 101);
        }
        for (var i = -901; i < -1; i++)
        {
            Tick(i, "Upstox", 1000 + i);
            Tick(i, "Groww", 1000 + i);
        }
        var old = Assert.IsType<PressureWindow>(cache.AtClose(market, End));
        Assert.Equal(100, old.Buy);
        Assert.Equal(0, old.PreviousBuy);
        Assert.Equal(80, old.FiveMinuteBuy);
        Assert.Equal(93, old.FifteenMinuteBuy);
        Assert.Equal("High", old.Confidence);
        Tick(-1, "Upstox", 999, End.AddMilliseconds(100));
        Tick(0, "Upstox", 1000);
        Assert.Equal(old, cache.AtClose(market, End));
        Tick(1, "Upstox", 1);
        var backup = Assert.IsType<PressureWindow>(cache.AtClose(market, End));
        Assert.Equal("Groww", backup.Provider);
        Assert.Equal("High", backup.Confidence);
        Assert.True(backup.SingleLotEvidence);
        Assert.True(backup.QualifiedAt(End));
        cache.Reset("Groww", market);
        Assert.Null(cache.AtClose(market, End));
        Assert.Null(cache.AtClose(market, End.AddMinutes(1)));
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void SkipStudyUsesMatchedLedgerNetOnlyAndAccountsForMissedWinner(string market)
    {
        var nifty = market == "nifty";
        DailyTradingTrade Trade(decimal net, int offset) => new(market, nifty ? "PaperTradeResult" : "MarketPaperPosition",
            Guid.NewGuid(), nifty ? Guid.NewGuid() : null, "INDEX100PE", "regular", "Buy", 1, 110, 115,
            End.AddMinutes(offset), End.AddMinutes(offset + 2), "Closed", "Exit", net + 20, 20, net,
            null, null, null, null);
        var loss = Trade(-200, 0);
        var win = Trade(110, 3);
        var noObservation = Trade(-50, 6);
        Assert.True(DailyPressureReviewReader.IsRegularTrade(loss));
        Assert.False(DailyPressureReviewReader.IsRegularTrade(loss with { Strategy = "Hero Zero|Test" }));
        Assert.False(DailyPressureReviewReader.IsRegularTrade(loss with { Strategy = "Expansion Pair|Test" }));
        var underlying = Guid.NewGuid();
        PressureObservation Observe(DailyTradingTrade t) => new(market, underlying, End, End.AddSeconds(2),
            100, Direction.Sell, Frame(false), new("Wait", "AbsorbedAtExtreme", Direction.Sell), t.SignalId ?? t.TradeId);
        var result = DailyPressureReviewReader.Summarize(market, [], [Observe(loss), Observe(win),
            Observe(win), Observe(Trade(-500, 9))], [loss, win, noObservation], []);
        Assert.Equal(2, result.RatedTrades);
        Assert.Equal(-140, result.ActualNet);
        Assert.Equal(-50, result.OmissionNet);
        Assert.Equal(110, result.MissedProfits);
        Assert.Equal(200, result.AvoidedLosses);
        Assert.Equal(200, result.ActualDrawdown);
        Assert.Equal(50, result.OmissionDrawdown);
        var advanced = Observe(win) with { Opinion = new("Advanced", "PullbackTurn", Direction.Sell) };
        var deferred = Observe(loss) with { EntryId = null, Opinion = new("Deferred","PressureReversed",Direction.Sell) };
        var active = DailyPressureReviewReader.Summarize(market,[deferred],[advanced,deferred],[win],[]);
        Assert.Equal(1,active.EarlyEntries);
        Assert.Equal(110,active.EarlyEntryNet);
        Assert.Equal(1,active.DeferredBreaks);
        Assert.Equal(0,active.AvoidedLosses);
        Assert.Equal(110,active.ActualNet);
        var rescued = advanced with
        {
            Window = Frame(false) with { Provider = "Groww", SingleLotEvidence = true },
            UpstoxReady = false, GrowwReady = true
        };
        var review = DailyPressureReviewReader.Summarize(market,[rescued with { EntryId = null }],[rescued],[win],[]);
        Assert.Equal(1,review.FeedChecks);
        Assert.Equal(1,review.GrowwRescues);
        Assert.Equal(1,review.GrowwReady);
        Assert.Equal(0,review.UpstoxReady);
        Assert.Equal(1,review.RatedScans);
        Assert.Equal(1,review.RatedTrades);
        Assert.Null(result.LateScans);
        Assert.Empty(result.FeedDetails);
        var timely = deferred with { SeenUtc = End + FuturesPressureEntryPolicy.Validity,
            UpstoxMinute = new("IncompleteMinute"), GrowwMinute = new("NoVolumeUpdate") };
        var late = timely with { EndUtc = End.AddMinutes(1), SeenUtc = timely.SeenUtc.AddMinutes(1).AddTicks(1),
            GrowwMinute = null };
        var summary = DailyPressureReviewReader.Summarize(market, [timely, late], [], [], []);
        Assert.Equal(1, summary.LateScans);
        Assert.Equal(0, summary.BookChecks);
        var sampled = timely with { Window = null, BookChecked = true,
            Book = new(5, End.AddSeconds(-1), "Groww", "FUT", 78, 254, 70) };
        var bookReport = DailyPressureReviewReader.Summarize(market, [sampled, late with { BookChecked = true }], [], [], []);
        Assert.Equal(1, bookReport.BookChecks);
        Assert.Equal(1, bookReport.BookScans);
        Assert.Equal(0, bookReport.RatedScans);
        Assert.Contains(new PressureFeedSummary("Upstox", "IncompleteMinute", 2), summary.FeedDetails);
        Assert.Contains(new PressureFeedSummary("Groww", "NoVolumeUpdate", 1), summary.FeedDetails);
        Assert.Contains(new PressureFeedSummary("Groww", "Unverified", 1), summary.FeedDetails);
        var gap = late with { GrowwMinute = new("IncompleteMinute", 16, 59, 2, 1, 3,
            Detail: "TradeGapOverEightSeconds", FirstGap: "unverified volume jump") };
        var report = DailyPressureReviewReader.Summarize(market, [gap, gap with { EndUtc = End }], [], [], []);
        var evidence = Assert.Single(report.FeedDetails, row => row.Provider == "Groww");
        Assert.Equal(2, evidence.Count);
        Assert.Equal(gap.EndUtc, evidence.LastBlockedMinuteEndUtc);
        Assert.Contains("16 classified trades · 59% volume", evidence.LastDetail);
        Assert.Contains("2 partial sizes · 1 missing books · 3 inside spread", evidence.LastDetail);
        Assert.Contains("first gap: unverified volume jump", evidence.LastDetail);
        Assert.Null(DailyPressureReviewReader.Summarize(market, [], [], [loss], []).OmissionNet);
        var conflict = Observe(win) with { Underlying = Guid.NewGuid() };
        Assert.Null(DailyPressureReviewReader.Summarize(market, [], [Observe(win), conflict], [win], []).OmissionNet);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public async Task ObserverKeepsOriginalCandleAndDowngradesEntryAfterConnectionLoss(string market)
    {
        var path = Directory.CreateTempSubdirectory("pressure-observer-test-");
        try
        {
            var spool = new AnalysisEvidenceSpool(path.FullName);
            var clock = new Clock();
            var cache = new WorkspaceFuturesPressureCache(clock);
            for (var i = -301; i < 0; i++)
            {
                var at = End.AddSeconds(i);
                cache.Observe(market, "FUT", "Upstox", at, at,
                    i is >= -120 and < -60 ? 99 : 101, 500 + i, 1, at, 99, 101);
            }
            await using var services = new ServiceCollection().BuildServiceProvider();
            using var evidence = new TradingEngineEvidenceRecorder(services.GetRequiredService<IServiceScopeFactory>(),
                clock, NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
            using var observer = new PressureShadowObserver(cache, clock, evidence,
                NullLogger<PressureShadowObserver>.Instance);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await observer.StartAsync(stop.Token);
            var id = Guid.NewGuid();
            var filled = Guid.NewGuid();
            var stale = Guid.NewGuid();
            observer.ObserveIfIdle(market);
            observer.ObserveIfIdle(market);
            var scan = observer.Scan(market, id, Bars(true), 60, Direction.Buy);
            observer.ObserveIfIdle(market);
            Assert.Equal("Confirm", scan?.Opinion.Action);
            observer.AtEntry(scan, filled, Direction.Buy);
            cache.Reset("Upstox", market);
            observer.AtEntry(scan, stale, Direction.Buy);
            while (Directory.EnumerateFiles(path.FullName, "*.json").Count() < 4)
                await Task.Delay(20, stop.Token);
            await observer.StopAsync(stop.Token);
            var rows = new List<PressureObservation>();
            await spool.FlushAsync((record, _) =>
            {
                Assert.Equal($"EngineEvidence.{market}.pressure", record.EventType);
                using var doc = JsonDocument.Parse(record.DetailsJson);
                rows.Add(doc.RootElement.GetProperty("evidence").Deserialize<PressureObservation>()!);
                return Task.CompletedTask;
            }, stop.Token);
            Assert.Equal(4, rows.Count);
            var feed = Assert.Single(rows, row => row.FeedOnly);
            Assert.Null(feed.EntryId);
            Assert.Equal("Unrated",feed.Opinion.Action);
            var alone = DailyPressureReviewReader.Summarize(market, [], [feed, feed], [], []);
            Assert.Equal(1, alone.FeedOnlyChecks);
            Assert.Equal(1, alone.FeedOnlyReady);
            Assert.Equal(0, alone.Scans);
            Assert.Equal(0, alone.RatedScans);
            var overlap = DailyPressureReviewReader.Summarize(market, [scan!], rows.ToArray(), [], []);
            Assert.Equal(0,overlap.FeedOnlyChecks);
            Assert.Equal(1,overlap.RatedScans);
            Assert.Contains(rows, row => row == scan);
            Assert.Contains(rows, row => row.EntryId == filled && row.Opinion.Action == "Confirm");
            Assert.Contains(rows, row => row.EntryId == stale && row.Opinion.Action == "Unrated");
        }
        finally { path.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("NSE", 65)]
    [InlineData("NSE", 30)]
    [InlineData("BSE", 20)]
    public void TimingComparisonRejectsStaleChangedOrMissingMarksAndUsesActualLotAndExchange(string exchange, int units)
    {
        var underlying = Guid.NewGuid();
        var trial = new PressureTimingTrial(End.AddSeconds(-50), "CE", "Missing marks", "INDEX100CE");
        OptionChainSnapshot Mark(int offset, decimal price, decimal volume, string source = "Groww",
            string symbol = "INDEX100CE") => new(Guid.NewGuid(), underlying, new(2026,12,31), source, End.AddMinutes(offset),
                End.AddMinutes(offset).AddSeconds(5), JsonSerializer.Serialize(new
                {
                    selectedStrikes = new[] { new GrowwOptionStrike(100, new(symbol, price, 99, volume, null), null) }
                }));
        var first = Mark(0, 101, 10);
        var wait = Mark(1, 103, 20);
        var last = Mark(5, 111, 30);
        PressureTimingTrial Compare(OptionChainSnapshot? next) =>
            DailyPressureReviewReader.Price(trial, first, next, last, units, exchange, []);
        decimal Cost(decimal entry) => PaperTradingCostModel.CalculateOptionCharges(
            [new(PaperOptionTransactionSide.Buy, entry, units), new(PaperOptionTransactionSide.Sell, 111, units)], exchange).Total;
        Assert.Equal(10 * units - Cost(101), Compare(wait).EarlierNet);
        Assert.Equal(8 * units - Cost(103), Compare(wait).LaterNet);
        Assert.Null(Compare(null).EarlierNet);
        Assert.Null(Compare(Mark(1, 103, 10)).EarlierNet);
        Assert.Null(Compare(Mark(1, 103, 20, "Upstox")).EarlierNet);
        Assert.Null(Compare(Mark(1, 103, 20, symbol: "INDEX110CE")).EarlierNet);
        Assert.Null(Compare(Mark(2, 103, 20)).EarlierNet);
    }
}
