using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class SensexContinuationEntryPolicyTests
{
    private const string Route = DirectionalParticipationPolicy.SensexStrategy;
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 4, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void FailedExtremeDefersOnlyTheAffectedContinuation(Direction side)
    {
        var bars = Window(side);
        var hold = Assert.IsType<SensexContinuationHold>(Assess(bars, side));
        Assert.Equal(62.26m, hold.Room);
        Assert.Equal(11730m, hold.InitialRisk);
        Assert.Equal(5515.98m, decimal.Round(hold.EstimatedNetReward, 2));
        var saved = JsonSerializer.Deserialize<SensexContinuationHold>(JsonSerializer.Serialize(hold));
        Assert.True(SensexContinuationEntryPolicy.BlocksRetry(saved, Route, side, bars));
        Assert.False(SensexContinuationEntryPolicy.BlocksRetry(saved, Route,
            side == Direction.Buy ? Direction.Sell : Direction.Buy, bars));
        foreach (var other in new[] { "Sensex early pullback resumption", "Sensex controlled early pullback",
                     "Sensex persistent directional thesis", DirectionalParticipationPolicy.NiftyStrategy })
        {
            Assert.Null(SensexContinuationEntryPolicy.Assess(other, side, bars, 585.45m, 586.75m, 528.10m, 200));
            Assert.False(SensexContinuationEntryPolicy.BlocksRetry(saved, other, side, bars));
        }
    }

    [Fact]
    public void NewStrikeWaitsUntilReclaimOrMomentumResetEvenAcrossNonSignalMinutes()
    {
        var bars = Window(Direction.Buy);
        var hold = Assert.IsType<SensexContinuationHold>(Assess(bars, Direction.Buy));
        bool Wait(params decimal[] closes) => SensexContinuationEntryPolicy.BlocksRetry(hold, Route,
            Direction.Buy, [.. bars, .. closes.Select((c,i) => Bar(31+i,c,c,c))]);
        Assert.True(Wait(85152.14m));
        Assert.False(Wait(85152.14m, 85160.82m, 85127m));
        Assert.False(Wait(85152.14m, 84800m, 85127m));
        Assert.False(SensexContinuationEntryPolicy.BlocksRetry(hold, Route, Direction.Buy,
            bars.Select(b => b with { OpenTimeUtc = b.OpenTimeUtc.AddDays(1) }).ToArray()));
    }

    [Fact]
    public void AcceptedBreakAdequateRewardAndIncompleteWindowsDoNotArm()
    {
        var bars = Window(Direction.Buy);
        Assert.Null(Assess(bars[1..], Direction.Buy));
        Assert.Null(SensexContinuationEntryPolicy.Assess(Route, Direction.Buy, bars, 199m, 200m, 180m, 200));
        Assert.Null(SensexContinuationEntryPolicy.Assess(Route, Direction.Buy, bars, null, 586.75m, 528.10m, 200));
        bars[^4] = bars[^4] with { Close = 85180m };
        Assert.Null(Assess(bars, Direction.Buy));
        bars = Window(Direction.Buy);
        bars[0] = bars[0] with { High = 85200m };
        Assert.Null(Assess(bars, Direction.Buy));
        bars = Window(Direction.Buy);
        bars[3] = bars[3] with { OpenTimeUtc = Start.AddSeconds(179) };
        Assert.Null(Assess(bars, Direction.Buy));
    }

    private static SensexContinuationHold? Assess(StrategyPriceBar[] bars, Direction side) =>
        SensexContinuationEntryPolicy.Assess(Route, side, bars, 585.45m, 586.75m, 528.10m, 200);

    private static StrategyPriceBar Bar(int minute, decimal high, decimal low, decimal close) =>
        new(Start.AddMinutes(minute), close, high, low, close);

    private static StrategyPriceBar[] Window(Direction side)
    {
        // Synthetic warm-up followed by the Dec 8 10:31 rejection and its put mirror.
        StrategyPriceBar[] calls = [.. Enumerable.Range(0, 26).Select(i => Bar(i, 84950m, 84900m, 84925m)),
            Bar(26, 85178.64m, 85088.65m, 85178.64m), Bar(27, 85192.27m, 85160.82m, 85177.75m),
            Bar(28, 85185.66m, 85171.45m, 85173.87m), Bar(29, 85179.46m, 85126.88m, 85128.24m),
            Bar(30, 85139.91m, 85090.51m, 85130.01m)];
        return side == Direction.Buy ? calls : calls.Select((b,i) =>
            Bar(i, 170000m - b.Low, 170000m - b.High, 170000m - b.Close)).ToArray();
    }
}
