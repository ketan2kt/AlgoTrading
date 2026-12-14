using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class NiftyMomentumPolicyTests
{
    private static readonly DateTimeOffset Open = IndexEntrySession.Start(new DateOnly(2026, 12, 14));
    private static readonly NiftyMomentumPolicy.Pair Cheap = new(2, 2, 2, 2, 5);
    private static StrategyPriceBar[] Bars(int n) => Enumerable.Range(0, n)
        .Select(i => new StrategyPriceBar(Open.AddMinutes(i), 1000, 1010, 990, 1000)).ToArray();

    private static StrategySignal? Signal(StrategyPriceBar[] bars, int sign, int used = 0, int extra = 0,
        NiftyMomentumPolicy.Pair? price = null, bool allowed = true)
    {
        var ctx = new StrategyEvaluationContext(Guid.NewGuid(), Open.AddMinutes(bars.Length), bars[^1].Close,
            1010, 990, 1, MarketRegime.StrongBullishTrend, null, .8m, true, allowed, null, used + extra);
        var peer = new NiftyMomentumPolicy.Peer(1000, 1000, 1000, 1000 + sign, 1000, 100);
        var basis = new NiftyMomentumPolicy.Reference(100, 1000, .1m);
        var result = NiftyMomentumPolicy.Evaluate(ctx, bars, basis, peer, peer, price ?? Cheap, used, extra);
        if (result is not null)
            Assert.True(NiftyMomentumPolicy.NeedsPair(bars, basis, peer, peer, used, extra));
        return result;
    }

    [Theory]
    [InlineData(1, Direction.Buy)]
    [InlineData(-1, Direction.Sell)]
    public void EarlyEdgeRequiresMomentumParticipationAndInexpensivePair(int sign, Direction side)
    {
        var bars = Bars(20);
        bars[^1] = bars[^1] with { Close = 1000 + sign * 7 };
        var signal = Assert.IsType<StrategySignal>(Signal(bars, sign, 2));
        Assert.Equal(side, signal.Direction);
        Assert.Equal(NiftyMomentumPolicy.Primary, signal.StrategyId);
        Assert.False(NiftyMomentumPolicy.TimeLimitReached(signal, Open.AddMinutes(139)));
        Assert.True(NiftyMomentumPolicy.TimeLimitReached(signal, Open.AddMinutes(140)));
        Assert.Null(Signal(bars, -sign));
        Assert.Null(Signal(bars, sign, 3));
        Assert.Null(Signal(bars, sign, allowed: false));
        Assert.Null(Signal(bars, sign, price: Cheap with { EarlierPut = null }));
        Assert.Null(Signal(bars, sign, price: Cheap with { EarlierPut = .8m }));
        Assert.Null(Signal(bars, sign, price: new(500, 500, 500, 500, 7)));
        Assert.Null(Signal(bars, sign, price: Cheap with { Days = 0 }));
        Assert.Null(Signal(bars, sign, price: Cheap with { Days = 9 }));
        bars[6] = bars[6] with { OpenTimeUtc = bars[7].OpenTimeUtc };
        Assert.Null(Signal(bars, sign));
    }

    [Theory]
    [InlineData(1, Direction.Buy)]
    [InlineData(-1, Direction.Sell)]
    public void OneOppositeCandleNearSessionExtremeAllowsOnlyOnePeerLedRetry(int sign, Direction side)
    {
        var bars = Bars(105);
        for (int j = 100; j < 105; j++)
            bars[j] = new(Open.AddMinutes(j), 1000, 1009, 991, 1000 - sign);
        var signal = Assert.IsType<StrategySignal>(Signal(bars, sign, 3));
        Assert.Equal(side, signal.Direction);
        Assert.Equal(NiftyMomentumPolicy.Pullback, signal.StrategyId);
        Assert.True(NiftyMomentumPolicy.TimeLimitReached(signal, Open.AddMinutes(165)));
        Assert.False(NiftyMomentumPolicy.TimeLimitReached(signal, Open.AddMinutes(164)));
        Assert.Null(Signal(bars, -sign));
        Assert.Null(Signal(bars, sign, 0, 1));
        Assert.Null(Signal(bars, sign, 3, 1));
        Assert.Null(Signal(bars, sign, price: Cheap with { Call = 0 }));
        Assert.Null(Signal(bars[..104], sign));
        bars[^1] = bars[^1] with { High = 1010, Low = 990 };
        Assert.Null(Signal(bars, sign));
    }

    [Fact]
    public void NoBrokerHistoryWhenThereIsNoPeerAlignmentOrBothQuotasAreSpent()
    {
        var bars = Bars(20);
        bars[^1] = bars[^1] with { Close = 1007 };
        var peer = new NiftyMomentumPolicy.Peer(100, 100, 100, 101, 100, 100);
        var basis = new NiftyMomentumPolicy.Reference(100, 1000, .1m);
        Assert.False(NiftyMomentumPolicy.NeedsPair(bars, basis, peer, peer with { Last = 99 }, 0, 0));
        Assert.False(NiftyMomentumPolicy.NeedsPair(bars, basis, peer, peer, 3, 1));
    }

    [Fact]
    public void TimedExitStopsAtSessionEndAndDoesNotAffectOtherStrategies()
    {
        var bars = Bars(300);
        bars[^1] = bars[^1] with { Close = 1007 };
        var signal = Assert.IsType<StrategySignal>(Signal(bars, 1));
        Assert.True(NiftyMomentumPolicy.TimeLimitReached(signal, Open.AddMinutes(360)));
        Assert.False(NiftyMomentumPolicy.TimeLimitReached(signal with { StrategyId = "other" }, Open.AddMinutes(360)));
        Assert.False(NiftyMomentumPolicy.Checkpoint(Open, Open.AddMinutes(330), 330));
    }
}
