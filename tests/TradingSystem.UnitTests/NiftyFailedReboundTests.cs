using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class NiftyFailedReboundTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 11, 9, 15, 0, TimeSpan.FromHours(5.5));

    // Opening weakness, then a rising sequence that stalls and rejects a new high.
    private static StrategyPriceBar[] Rebound()
    {
        var bars = Enumerable.Range(0, 65).Select(i =>
        {
            var price = i < 20 ? 25400m : i < 35 ? 25320m : 25200m;
            return new StrategyPriceBar(Start.AddMinutes(i), price, price + 4, price - 4, price);
        }).ToArray();
        for (var i = 0; i < 14; i++)
        {
            var close = 25180m + 6 * i;
            bars[50 + i] = new(Start.AddMinutes(50 + i), close - 5, close + 2, close - 7, close);
        }
        bars[61] = new(Start.AddMinutes(61), 25244, 25252, 25242, 25250);
        bars[62] = new(Start.AddMinutes(62), 25250, 25256, 25241, 25254);
        bars[63] = new(Start.AddMinutes(63), 25256, 25260, 25252, 25259);
        bars[64] = new(Start.AddMinutes(64), 25260, 25261, 25254, 25255);
        return bars;
    }

    private static StrategyEvaluationContext Context(StrategyPriceBar[] bars) =>
        new(Guid.Empty, bars[^1].OpenTimeUtc.AddMinutes(1), bars[^1].Close, 25404, 25396, 1m,
            MarketRegime.GapUpRejection, Direction.Sell, .75m, true, true, null, 0)
        {
            Vwap = 25310m, FastEma = 25240m, SlowEma = 25230m, AtrPercent = .04m,
            RecentCandles = bars.TakeLast(30).ToArray()
        };

    [Fact]
    public void NewHighRejectsBelowSessionMeanWhileMarketStillFacesDown()
    {
        var bars = Rebound();
        var c = Context(bars);
        var signal = Assert.IsType<StrategySignal>(NiftyFailedReboundPolicy.Find(c, bars));
        Assert.Equal(Direction.Sell, signal.Direction);
        Assert.True(signal.ProposedStopLoss > bars[^1].High);
        Assert.True(signal.ProposedTarget < signal.ProposedEntry);
        var snapshot = NiftySignalFeaturePolicy.EntryStructure(c, signal);
        Assert.True(snapshot.RoomToRiskRatio > .6m);
        var ordinary = NiftySignalFeaturePolicy.EntryStructure(c, signal with { StrategyId = "ema-pullback-continuation" });
        Assert.True(ordinary.RoomToRiskRatio < .6m);
        Assert.Null(NiftyFailedReboundPolicy.Find(c with { RegimeBias = Direction.Buy }, bars));
        Assert.Null(NiftyFailedReboundPolicy.Find(c with { DataTradingPermitted = false }, bars));
        Assert.Null(NiftyFailedReboundPolicy.Find(c with { RegimeTradingPermitted = false }, bars));
        Assert.Null(NiftyFailedReboundPolicy.Find(c with { Vwap = c.CurrentPrice }, bars));
        Assert.Null(NiftyFailedReboundPolicy.Find(c with { CandleIntervalSeconds = 300 }, bars));
        Assert.Null(NiftyFailedReboundPolicy.Find(c, bars.Where((_, i) => i != 27).ToArray()));
        Assert.Null(NiftyFailedReboundPolicy.Find(c with { ObservedAtUtc = c.ObservedAtUtc.AddMinutes(1) }, bars));
        bars[27] = bars[26];
        Assert.Null(NiftyFailedReboundPolicy.Find(c, bars));
    }

    [Fact]
    public void ReentryNeedsEntirelyNewStructureAndARejectedHigh()
    {
        var bars = Rebound();
        var c = Context(bars);
        var signal = Assert.IsType<StrategySignal>(NiftyFailedReboundPolicy.Find(c, bars));
        var recent = c.RecentCandles.ToArray();
        var previous = recent[0].OpenTimeUtc.AddMinutes(-1);
        Assert.False(StructuralReentryPolicy.Evaluate(recent, Direction.Sell, previous, false, true).Permitted);
        Assert.True(NiftyFailedReboundPolicy.CheckReentry(signal, recent, previous, false).NewStructureObserved);
        Assert.False(NiftyFailedReboundPolicy.CheckReentry(signal, recent, recent[0].OpenTimeUtc, false).Permitted);
        Assert.False(NiftyFailedReboundPolicy.CheckReentry(signal with { StrategyId = "ema-pullback-continuation" },
            recent, previous, false).Permitted);
        recent[^1] = recent[^1] with { High = recent[^2].High };
        Assert.False(NiftyFailedReboundPolicy.CheckReentry(signal, recent, previous, false).Permitted);
    }

    [Fact]
    public void NeverReplacesASelectedEntryOrReusesAnExpiredSignal()
    {
        var bars = Rebound();
        var c = Context(bars);
        var signal = Assert.IsType<StrategySignal>(NiftyFailedReboundPolicy.Find(c, bars));
        var chosen = new StrategyEvaluationResult(signal with { StrategyId = "existing" }, []);
        Assert.Same(chosen, NiftyEntryOpportunityPolicy.OfferFailedRebound(chosen, c, bars, [], c.ObservedAtUtc));
        var empty = new StrategyEvaluationResult(null, []);
        Assert.Same(empty, NiftyEntryOpportunityPolicy.OfferFailedRebound(empty, c, bars, [], signal.ExpiresAtUtc));
        Assert.Same(empty, NiftyEntryOpportunityPolicy.OfferFailedRebound(empty, c, bars, [], c.ObservedAtUtc.AddSeconds(-1)));
    }
}
