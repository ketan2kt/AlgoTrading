using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class IndependentEntryTests
{
    private static readonly DateTimeOffset Start = IndexEntrySession.Start(new DateOnly(2026, 12, 24));

    private static StrategyPriceBar[] InsideBar(bool put)
    {
        var bars = Enumerable.Range(0, 20)
            .Select(i => new StrategyPriceBar(Start.AddMinutes(i), 100, 101, 99, 100)).ToArray();
        bars[^3] = new(Start.AddMinutes(17), 100, 100.6m, 99.4m, 100);
        bars[^2] = new(Start.AddMinutes(18), 100, 100.4m, 99.6m, 100.1m);
        bars[^1] = new(Start.AddMinutes(19), 100, 101.2m, 99.9m, 100.9m);
        return !put ? bars : bars.Select(b => b with { Open = 200 - b.Open, High = 200 - b.Low,
            Low = 200 - b.High, Close = 200 - b.Close }).ToArray();
    }

    private static StrategyEvaluationContext Context(StrategyPriceBar[] bars) =>
        new(Guid.NewGuid(), Start.AddMinutes(20), bars[^1].Close, 101, 99, 1,
            MarketRegime.RangeBound, null, .85m, true, true, null, 0)
        { RecentCandles = bars, Vwap = 100m, FastEma = 101, SlowEma = 100, AtrPercent = 2 };

    private sealed class Independent(string name, Direction side) : ITradingStrategy
    {
        public string StrategyId => name;
        public string Version => "1";
        public StrategySignal? Evaluate(StrategyEvaluationContext c) => EvaluateDetailed(c).Signal;
        public StrategyEvaluationResult EvaluateDetailed(StrategyEvaluationContext c) =>
            c.LastSignalAtUtc != null ? new(null, ["cooldown"]) :
                new(new(Guid.NewGuid(), name, Version, c.InstrumentId, side, SignalEntryType.Market,
                    c.CurrentPrice, side == Direction.Buy ? 99 : 102, side == Direction.Buy ? 104 : 97,
                    2, .8m, c.Regime, ["test"], [], c.ObservedAtUtc, c.ObservedAtUtc.AddSeconds(30)), []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LowVolatilityIsNotAChartVetoButUnhealthyInputsStillAre(bool put)
    {
        var bars = InsideBar(put);
        var c = Context(bars) with { Regime = MarketRegime.LowVolatilityCompression,
            RegimeTradingPermitted = false, RelaxedNiftyEntries = true };
        var p = IndexStrategyPortfolio.Create(new(), new());
        var signals = IndexChartStrategies.Discover(p, c, bars, new(), out _, out var scanned);
        Assert.Equal(13, scanned.Distinct().Count());
        Assert.Contains(signals, s => s.StrategyId == IndexChartStrategies.Inside &&
            s.Direction == (put ? Direction.Sell : Direction.Buy));
        Assert.False(c.RegimeTradingPermitted);
        Assert.Empty(IndexChartStrategies.Discover(p, c with { DataTradingPermitted = false }, bars, new()));
        Assert.Empty(IndexChartStrategies.Discover(p, c with { Regime = MarketRegime.Uncertain }, bars, new()));
        Assert.Empty(IndexChartStrategies.Discover(p, c with { RelaxedNiftyEntries = false }, bars, new()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisagreementAndOtherStrategiesCooldownDoNotVetoIndependentSignals(bool nifty)
    {
        var bars = InsideBar(false);
        var c = Context(bars) with { RelaxedNiftyEntries = nifty };
        var p = new CompositeTradingStrategy([new Independent("a", Direction.Buy),
            new Independent("b", Direction.Sell), new Independent("c", Direction.Buy)]);
        Assert.Null(p.EvaluateDetailed(c).Signal);
        var all = IndexChartStrategies.Discover(p, c, bars, new());
        Assert.Contains(all, v => v.StrategyId == "a");
        Assert.Contains(all, v => v.StrategyId == "b");
        Assert.Contains(all, v => v.StrategyId == "c");
        c = c with { LastSignalAtUtc = c.ObservedAtUtc,
            LastEntryByStrategy = new Dictionary<string, DateTimeOffset> { ["a"] = c.ObservedAtUtc } };
        var remaining = IndexChartStrategies.Discover(p, c, bars, new());
        Assert.DoesNotContain(remaining, v => v.StrategyId == "a");
        Assert.Contains(remaining, v => v.StrategyId == "b");
        Assert.Contains(remaining, v => v.StrategyId == "c");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BothIndexesCanReactToAClosedInsideRangeWithoutFutures(bool put)
    {
        var bars = InsideBar(put);
        var c = Context(bars) with { Vwap = 0, RelaxedNiftyEntries = true };
        var p = IndexStrategyPortfolio.Create(new(), new());
        Assert.Equal(8, p.Scan(c).Count);
        Assert.Equal(7, p.Scan(c with {RelaxedNiftyEntries = false}).Count);
        var snapshot = new DecisionFeatureSnapshotV2("v", "sensex", bars[^1].OpenTimeUtc,
            c.CurrentPrice, "", null, 0, new(IntradayMarketStateV2.StructuredRange, null,
                .85m, 0, 0, 0, 0, 0, 0, []), "", 0, 100, 100, 2, 0, 101, 99, null, null, [], []);
        var n = IndexChartStrategies.Discover(p, c, bars, new());
        var rejected = IndexChartStrategies.Discover(p, c, bars, new() { MinimumScore = .90m }, out var evidence);
        Assert.DoesNotContain(rejected, x => x.StrategyId == IndexChartStrategies.Inside);
        Assert.Contains(evidence.FailedConditions, reason =>
            reason.StartsWith($"{IndexChartStrategies.Inside} {(put ? "PE" : "CE")}: Confidence:", StringComparison.Ordinal));
        var s = IndexChartStrategies.ForSensex(p, c.InstrumentId, snapshot, bars, new(), [], out var first);
        Assert.Equal(5, first.Length);
        Assert.All(first, id => Assert.True(IndexChartStrategies.PriceOnly(id)));
        IndexChartStrategies.ForSensex(p, c.InstrumentId, snapshot with { Vwap = 100, RelativeVolume = 1 },
            bars, new(), [], out var recovered);
        Assert.Equal(12, recovered.Distinct().Count());
        Assert.Equal(7, recovered.Count(id => !IndexChartStrategies.PriceOnly(id)));
        var admitted = IndexChartStrategies.QualifySensex(s, bars, c.ObservedAtUtc,
            _ => new(true, "ready", []));
        Assert.Contains(admitted, a => a.Candidate.Strategy == IndexChartStrategies.Inside &&
            a.Opportunity != null && a.Candidate.Direction == (put ? Direction.Sell : Direction.Buy));
        foreach (var list in new[] { n, s })
        {
            var candidate = Assert.Single(list, x => x.StrategyId == IndexChartStrategies.Inside);
            Assert.Equal(put ? Direction.Sell : Direction.Buy, candidate.Direction);
            Assert.Equal(c.ObservedAtUtc, candidate.MarketDataTimestampUtc);
            Assert.Empty(IndexChartStrategies.QualifySensex(list, bars, c.ObservedAtUtc.AddMinutes(1),
                _ => new(true, "ready", [])));
        }
        Assert.Empty(IndexChartStrategies.Discover(p, c with { DataTradingPermitted = false }, bars, new()));
        Assert.Empty(IndexChartStrategies.ForSensex(p, c.InstrumentId, snapshot, bars[..^1], new(), []));
        Assert.DoesNotContain(IndexChartStrategies.ForSensex(p, c.InstrumentId, snapshot, bars,
            new(), [(IndexChartStrategies.Inside, c.ObservedAtUtc.AddMinutes(-1))]),
            x => x.StrategyId == IndexChartStrategies.Inside);
        bars[10] = bars[9];
        Assert.Empty(IndexChartStrategies.Discover(p, c, bars, new()));
        Assert.Empty(IndexChartStrategies.ForSensex(p, c.InstrumentId, snapshot, bars, new(), []));
    }
}
