using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class IndexSessionReadTests
{
    private static readonly DateTimeOffset Start = IndexEntrySession.Start(new DateOnly(2026, 12, 30));

    private static StrategyPriceBar[] Session(int count, decimal first = 99.85m, decimal atTen = 100.1m)
    {
        var bars = Enumerable.Range(0, count).Select(i =>
            new StrategyPriceBar(Start.AddMinutes(i), 100m, 100.5m, 99.5m, 100m)).ToArray();
        if (count >= 15) bars[14] = bars[14] with { Close = first };
        if (count >= 30) bars[29] = bars[29] with { Close = 99.94m };
        if (count >= 45) bars[44] = bars[44] with { Close = atTen };
        return bars;
    }

    private static IndexSessionRead? Read(StrategyPriceBar[] bars) =>
        IndexSessionRead.Read(bars, Start.AddMinutes(bars.Length));

    private static StrategyEvaluationContext Context(StrategyPriceBar[] bars) =>
        new(Guid.NewGuid(), Start.AddMinutes(bars.Length), bars[^1].Close, 100.5m, 99.5m, 1m,
            MarketRegime.RangeBound, null, .85m, true, true, null, 0)
        { RecentCandles = bars.TakeLast(30).ToArray(), Vwap = 100m, RelaxedNiftyEntries = true };

    [Fact]
    public void CheckpointsDoNotUseTheNextBarOrInventMissingHistory()
    {
        var bars = Session(45);
        Assert.Null(Read(bars[..14]));
        Assert.Null(Read(bars[..29])!.At0945);
        Assert.Equal(99.94m, Read(bars[..30])!.At0945);
        Assert.Null(Read(bars[..44])!.At1000);
        var ten = Read(bars)!;
        Assert.Equal(99.925m, ten.Midpoint);
        Assert.Equal("Reversed up", ten.OpeningState);
        Assert.Equal("Unknown", ten.Gap);
        Assert.True(ten.Recovered);
        Assert.True(ten.RecoveryDue);
        Assert.False(Read(Session(46))!.RecoveryDue);
        var auction = new StrategyPriceBar(Start.AddMinutes(-1), 90, 90, 90, 90);
        Assert.Equal(ten, ReadWithAuction());
        IndexSessionRead? ReadWithAuction() => IndexSessionRead.Read([auction, ..bars], Start.AddMinutes(45));
        Assert.Null(IndexSessionRead.Read(bars, Start.AddMinutes(44)));
        Assert.Null(IndexSessionRead.Read(bars[1..], Start.AddMinutes(45)));
        bars[11] = bars[10];
        Assert.Null(Read(bars));
        bars[11] = bars[11] with { OpenTimeUtc = Start.AddMinutes(11), High = 0 };
        Assert.Null(Read(bars));
    }

    [Theory]
    [InlineData(9960, "Gap down")]
    [InlineData(9970, "Minor down")]
    [InlineData(9990, "Flat")]
    [InlineData(10010, "Flat")]
    [InlineData(10025, "Minor up")]
    [InlineData(10040, "Gap up")]
    public void GapUsesPreviousCloseAndInclusiveBoundaries(int open, string gap)
    {
        var read = Read(Session(15))! with { Open = open, ReferenceClose = 10000m };
        Assert.Equal(gap, read.Gap);
    }

    [Theory]
    [InlineData(1, Direction.Buy)]
    [InlineData(-1, Direction.Sell)]
    public void WarningStartsOnlyAfterAHeldOpeningAndResetsOnRecovery(int sign, Direction original)
    {
        var bars = Session(60, 100m + .4m * sign, 100m + .2m * sign);
        bars[49] = bars[49] with { Close = 100m + .1m * sign };
        bars[54] = bars[54] with { Close = 100m - .1m * sign };
        bars[59] = bars[59] with { Close = 100m + .3m * sign };
        Assert.Equal("None", Read(bars[..49])!.Warning);
        var fading = Read(bars[..50])!;
        Assert.Equal("Midpoint lost", fading.Warning);
        Assert.Equal(-1, fading.Priority(original));
        Assert.Equal(0, fading.Priority(original == Direction.Buy ? Direction.Sell : Direction.Buy));
        Assert.Equal("Midpoint lost", Read(bars[..54])!.Warning);
        Assert.Equal("Open crossed", Read(bars[..55])!.Warning);
        Assert.Equal("None", Read(bars)!.Warning);
        bars[44] = bars[44] with { Close = 100m };
        Assert.Equal("None", Read(bars[..55])!.Warning);
    }

    [Theory]
    [InlineData(1, Direction.Buy)]
    [InlineData(-1, Direction.Sell)]
    public void MiddayNeedsBothMomentumAndBreakOfPriorRange(int sign, Direction side)
    {
        foreach (var count in new[] { 160, 165, 280, 285 })
        {
            var bars = Session(count + 5, 100, 100);
            bars[count-1] = bars[count-1] with { High = 101, Low = 99, Close = 100m + .6m * sign };
            Assert.Null(Read(bars[..(count - 1)])!.MiddayContinuation);
            var read = Read(bars[..count])!;
            if (count is 160 or 285)
            {
                Assert.Null(read.MiddayContinuation);
                continue;
            }
            Assert.Equal(side, read.MiddayContinuation);
            Assert.Equal(1, read.Priority(side));
            Assert.Equal(side, Read(bars[..(count + 4)])!.MiddayContinuation);
            Assert.Null(Read(bars)!.MiddayContinuation);
            bars[count-35] = bars[count-35] with { High = 101, Low = 99 };
            Assert.Null(Read(bars[..count])!.MiddayContinuation);
            bars[count-35] = bars[count-36] with { OpenTimeUtc = Start.AddMinutes(count-35) };
            bars[count-16] = bars[count-16] with { Close = 100m + .49m * sign };
            Assert.Null(Read(bars[..count])!.MiddayContinuation);
        }
    }

    private static IReadOnlyList<StrategySignal> Scan(StrategyPriceBar[] bars, bool sensex,
        bool alreadyEntered = false, decimal minimum = .6m)
    {
        var c = Context(bars);
        var options = new PriceActionStrategyOptions { MinimumScore = minimum };
        var portfolio = IndexStrategyPortfolio.Create(new(), new());
        var id = alreadyEntered ? IndexSessionRead.Recovery : IndexChartStrategies.SessionOpen;
        var entry = c.ObservedAtUtc.AddSeconds(-1);
        if (!sensex)
            return IndexChartStrategies.Discover(portfolio, c with
            {
                LastEntryByStrategy = new Dictionary<string, DateTimeOffset> { [id] = entry },
                TradesByStrategyToday = new Dictionary<string, int> { [id] = 1 }
            }, bars, options);
        var snapshot = new DecisionFeatureSnapshotV2("v", "sensex", bars[^1].OpenTimeUtc,
            c.CurrentPrice, "", null, 0, new(IntradayMarketStateV2.StructuredRange, null,
                .85m, 0, 0, 0, 0, 0, 0, []), "", 0, 100, 100, 2, 0, 101, 99, null, null, [], []);
        return IndexChartStrategies.ForSensex(portfolio, c.InstrumentId, snapshot, bars,
            options, [(id, entry)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryIsCeOnlyAtTenAndCannotBypassCommonChecks(bool sensex)
    {
        var bars = Session(45);
        var signal = Assert.Single(Scan(bars, sensex), IsRecovery);
        Assert.Equal(Direction.Buy, signal.Direction);
        Assert.Equal(Start.AddMinutes(45), signal.MarketDataTimestampUtc);
        Assert.Equal(100m, signal.IndexConfirmationLevel);
        Assert.DoesNotContain(Scan(Session(44), sensex), IsRecovery);
        Assert.DoesNotContain(Scan(Session(46), sensex), IsRecovery);
        Assert.DoesNotContain(Scan(Session(45, 100.2m, 99.9m), sensex), IsRecovery);
        Assert.DoesNotContain(Scan(Session(45, 99.851m), sensex), IsRecovery);
        Assert.DoesNotContain(Scan(Session(45, 99.7m, 100m), sensex), IsRecovery);
        Assert.DoesNotContain(Scan(bars, sensex, alreadyEntered:true), IsRecovery);
        Assert.DoesNotContain(Scan(bars, sensex, minimum:.90m), IsRecovery);
        bars[^1] = bars[^1] with { High = 101m, Close = 100.9m };
        Assert.DoesNotContain(Scan(bars, sensex), IsRecovery);
        bars[1] = bars[0];
        Assert.DoesNotContain(Scan(bars, sensex), IsRecovery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryCanReachQuoteSelectionThroughActualMarketGates(bool sensex)
    {
        var open = sensex ? 82000m : 25200m;
        var step = open / 25200m;
        var bars = Enumerable.Range(0, 45).Select(i =>
        {
            decimal offset = i < 15 ? -3m * (i + 1) : -45m + 1.5m * (i - 14);
            decimal close = open + step * offset;
            return new StrategyPriceBar(Start.AddMinutes(i), close + step * (i < 15 ? 3m : -1.5m),
                close + 4m * step, close - 6m * step, close);
        }).ToArray();
        bars[^1] = new(Start.AddMinutes(44), open - 1.5m * step, open + 6m * step,
            open - 3m * step, open + 4m * step);
        var previous = Enumerable.Range(0, 375).Select(i => new StrategyPriceBar(
            Start.AddDays(-1).AddMinutes(i), open, open + 90m * step, open - 90m * step, open)).ToArray();
        var features = NiftySignalFeaturePolicy.Calculate(bars, bars.Select(b => b with { Volume = 1000m }).ToArray(),
            new TimeOnly(9,30))!;
        var ctx = Context(bars) with
        {
            Regime = MarketRegime.StrongBullishTrend, RegimeBias = Direction.Buy,
            OpeningRangeHigh = features.OpeningRangeHigh, OpeningRangeLow = features.OpeningRangeLow,
            Vwap = features.Vwap, SlowEma = features.SlowEma, FastEma = features.FastEma,
            AtrPercent = features.AtrPercent, RecentCandles = bars,
            MarketStructure = MarketStructureAnalyzer.Analyze(bars)
        };
        var signal = Assert.Single(Scan(bars, sensex), IsRecovery);
        if (!sensex)
        {
            var result = NiftyEntryOpportunityPolicy.EvaluateIndependent(ctx, signal, bars, previous, ctx.ObservedAtUtc);
            Assert.True(result.Signal?.Opportunity != null, string.Join(" ", result.FailedConditions));
            return;
        }
        var entries = IndexChartStrategies.QualifySensex([signal], bars, ctx.ObservedAtUtc, choice =>
        {
            var ready = SensexEntryOpportunityReadiness.Assess(choice, bars, previous,
                SensexSetupLifecyclePolicy.Evaluate(bars), features.Vwap, 60, ctx.ObservedAtUtc);
            Assert.True(ready.Permitted, ready.Stage + " " + string.Join(" ", ready.Reasons));
            return ready;
        });
        Assert.NotNull(Assert.Single(entries).Opportunity);
    }

    private static bool IsRecovery(StrategySignal signal) => signal.StrategyId == IndexSessionRead.Recovery;

    [Fact]
    public void SensexRecoveryStillRequiresReadinessAndMustHoldAboveTheOpenAtExecution()
    {
        var bars = Session(45);
        var signal = Assert.Single(Scan(bars, true), IsRecovery);
        var now = signal.MarketDataTimestampUtc;
        Assert.Empty(IndexChartStrategies.QualifySensex([signal], bars, now, _ => new(false, "blocked", [])));
        var selected = Assert.Single(IndexChartStrategies.QualifySensex([signal], bars, now, _ => new(true, "ready", [])));
        var area = Assert.IsType<EntryOpportunity>(selected.Opportunity);
        Assert.True(EntryOpportunityPolicy.AllowsExecution(area, now, 100.1m, bars));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(area, now, 100m, bars));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(area, now, 101m, bars));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(area, area.ExpiresAtUtc.AddSeconds(1), 100.1m, bars));
    }
}
