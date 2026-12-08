using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class NiftySignalFeaturePolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 4,
        3, 45, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void SelectedAdmissionMatchesProductionGeometryInsteadOfUndirectedDisplay(Direction direction)
    {
        var bars = Enumerable.Range(0, 20).Select(i => Bar(i, 100m, 101m, 99m, 100m)).ToArray();
        var context = new StrategyEvaluationContext(Guid.NewGuid(), Start.AddMinutes(100),
            100m, 110m, 90m, 1m, MarketRegime.StrongBullishTrend, direction, .8m, true, true, null, 0)
            { RecentCandles = bars, Vwap = 100m, AtrPercent = 2m };
        var sign = direction == Direction.Buy ? 1m : -1m;
        var signal = new StrategySignal(Guid.NewGuid(), "existing-strategy", "fixture", context.InstrumentId,
            direction, SignalEntryType.Market, 100m, 100m - sign * 10m, 100m + sign * 18m,
            1.8m, .8m, context.Regime, [], [], context.ObservedAtUtc, context.ObservedAtUtc.AddMinutes(1));
        var expected = MarketStructureQualityAnalyzer.Analyze(context.RecentCandles, signal.Direction,
            context.CurrentPrice, context.Vwap, context.AtrPercent, context.OpeningRangeHigh,
            context.OpeningRangeLow, Math.Abs(signal.ProposedEntry - signal.ProposedStopLoss));
        var actual = NiftySignalFeaturePolicy.EntryStructure(context, signal);
        Assert.Null(NiftySignalFeaturePolicy.EntryStructure(context).RoomToRiskRatio);
        Assert.Equal(.10m, actual.RoomToRiskRatio);
        Assert.Equal(expected.State, actual.State);
        Assert.Equal(expected.RoomToRiskRatio, actual.RoomToRiskRatio);
        Assert.Equal(expected.Reasons, actual.Reasons);
        Assert.Equal(100m - sign * 10m, signal.ProposedStopLoss);
    }

    [Fact]
    public void CalculatesAlignedVolumeWeightedFeaturesWithoutFutureCandles()
    {
        var spot = new[]
        {
            Bar(0, 100m, 102m, 98m, 101m),
            Bar(1, 101m, 104m, 100m, 103m),
            Bar(2, 103m, 106m, 102m, 105m)
        };
        var futures = new[]
        {
            Bar(0, 100m, 102m, 98m, 101m) with { Volume = 100m },
            Bar(1, 101m, 104m, 100m, 103m) with { Volume = 200m },
            Bar(2, 103m, 106m, 102m, 105m) with { Volume = 300m }
        };

        var result = Assert.IsType<NiftySignalFeatures>(
            NiftySignalFeaturePolicy.Calculate(spot, futures,
                new TimeOnly(9, 20)));

        Assert.Equal(2m, result.RelativeFuturesVolume);
        Assert.Equal(103m, result.Vwap);
        Assert.Equal(102m, result.OpeningRangeHigh);
        Assert.Equal(98m, result.OpeningRangeLow);
        Assert.Equal(102.12m, result.FastEma);
        Assert.InRange(result.SlowEma, 101.52m, 101.54m);
        Assert.InRange(result.AtrPercent, 3.80m, 3.82m);
    }

    [Fact]
    public void MissingAlignedVolumeFailsClosed()
    {
        var spot = new[]
        {
            Bar(0, 100m, 102m, 98m, 101m),
            Bar(1, 101m, 104m, 100m, 103m)
        };
        var future = new[]
        {
            Bar(2, 100m, 102m, 98m, 101m) with { Volume = 100m },
            Bar(3, 101m, 104m, 100m, 103m) with { Volume = 200m }
        };

        Assert.Null(NiftySignalFeaturePolicy.Calculate(spot, future,
            new TimeOnly(9, 20)));
    }

    [Theory]
    [InlineData(100, 1)]
    [InlineData(25, .25)]
    [InlineData(0, 0)]
    public void OpeningSpikeDoesNotPoisonLaterParticipationAndWeakCurrentVolumeStaysWeak(
        decimal latestVolume, decimal expectedRelativeVolume)
    {
        var spot = Enumerable.Range(0, 22).Select(index =>
            Bar(index, 100m, 102m, 99m, 101m)).ToArray();
        var futures = spot.Select((bar, index) => bar with
        {
            Volume = index == 0 ? 600_000m : index == 21 ? latestVolume : 100m
        }).ToArray();
        var result = Assert.IsType<NiftySignalFeatures>(NiftySignalFeaturePolicy.Calculate(
            spot, futures, new TimeOnly(9, 20)));
        Assert.Equal(expectedRelativeVolume, result.RelativeFuturesVolume);
    }

    private static StrategyPriceBar Bar(int index, decimal open,
        decimal high, decimal low, decimal close) =>
        new(Start.AddMinutes(index * 5), open, high, low, close);
}
