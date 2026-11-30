using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using System.Text.Json;

namespace TradingSystem.UnitTests;

public sealed class MorningOpeningContextPolicyTests
{
    [Fact]
    public void RecordedOpeningRotationsAndConfirmedWinnersHaveStableDecisions()
    {
        using var stream = typeof(MorningOpeningContextPolicyTests).Assembly.GetManifestResourceStream(
            "TradingSystem.UnitTests.RegressionFixtures.morning-opening-context-20261130.json")!;
        using var doc = JsonDocument.Parse(stream);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            var at = row.GetProperty("at").GetDateTimeOffset();
            var time = TimeOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
            var direction = row.GetProperty("symbol").GetString()!.EndsWith("CE", StringComparison.Ordinal) ? Direction.Buy : Direction.Sell;
            var strategy = row.GetProperty("strategy").GetString()!;
            var bars = row.GetProperty("bars").EnumerateArray().Select(b => new StrategyPriceBar(
                b.GetProperty("at").GetDateTimeOffset(), b.GetProperty("o").GetDecimal(),
                b.GetProperty("h").GetDecimal(), b.GetProperty("l").GetDecimal(), b.GetProperty("c").GetDecimal())).ToArray();
            Assert.All(bars, b => Assert.True(b.OpenTimeUtc.AddMinutes(1) <= at));
            var expected = row.GetProperty("permitted").GetBoolean();
            var result = MorningOpeningContextPolicy.Evaluate(time, bars, direction, 60, strategy);
            Assert.True(result.Applies);
            Assert.Equal(expected, result.Permitted);
            // A rejected candidate must really reach the shared production/replay
            // prequote slice, not exist only in an offline screening function.
            if (!expected)
            {
                var structure = MarketStructureQualityAnalyzer.Analyze(bars, direction,
                    bars[^1].Close, bars[^1].Close, .1m, bars.Take(15).Max(b => b.High), bars.Take(15).Min(b => b.Low));
                var frames = MultiTimeframeDecisionPolicy.Analyze(bars, direction,
                    bars.Take(15).Max(b => b.High), bars.Take(15).Min(b => b.Low));
                Assert.Equal("MorningOpeningContextRejected", NiftyPreQuoteEntryGatePolicy.Evaluate(
                    time, bars, [], direction, structure, frames, 60, 10m,
                    bars.Take(15).Max(b => b.High), bars.Take(15).Min(b => b.Low), strategy: strategy).RejectionOutcome);
                Assert.Equal("MorningOpeningContextRejected", BankIndexPreQuoteGatePolicy.Evaluate(
                    bars, [], direction, 10m, bars.Take(3).Max(b => b.High), bars.Take(3).Min(b => b.Low)).RejectionOutcome);
            }
        }
    }

    private static StrategyPriceBar[] Rotation() => Enumerable.Range(0, 30)
        .Select(i => new StrategyPriceBar(new DateTimeOffset(2026, 11, 25, 9, 15, 0,
            TimeSpan.FromHours(5.5)).AddMinutes(i), i == 0 ? 100m : 110m,
            120m, 90m, 110m)).ToArray();

    [Fact]
    public void UnconfirmedCounterOpeningRotationWaitsForStructureOnEitherSide()
    {
        var bars = Rotation();
        Assert.False(MorningOpeningContextPolicy.Evaluate(new(9, 45), bars, Direction.Sell).Permitted);
        var mirror = bars.Select(b => new StrategyPriceBar(b.OpenTimeUtc,
            200-b.Open, 200-b.Low, 200-b.High, 200-b.Close)).ToArray();
        Assert.False(MorningOpeningContextPolicy.Evaluate(new(9, 45), mirror, Direction.Buy).Permitted);
        Assert.True(MorningOpeningContextPolicy.Evaluate(new(9, 45), bars, Direction.Buy).Permitted);
    }

    [Theory]
    [InlineData(9, 29, true)]
    [InlineData(9, 30, false)]
    [InlineData(10, 59, false)]
    [InlineData(11, 0, true)]
    [InlineData(13, 0, true)]
    public void OnlyMorningWindowChanges(int hour, int minute, bool allowed) =>
        Assert.Equal(allowed, MorningOpeningContextPolicy.Evaluate(new(hour, minute),
            Rotation().Take(15).ToArray(), Direction.Sell).Permitted);

    [Fact]
    public void RangeRejectionAndOutsideOpeningRangeRemainEligible()
    {
        var bars = Rotation();
        Assert.True(MorningOpeningContextPolicy.Evaluate(new(9, 45), bars, Direction.Sell,
            strategy: "Sensex range-edge rejection").Permitted);
        bars[^1] = bars[^1] with { High = 125m, Close = 124m };
        Assert.True(MorningOpeningContextPolicy.Evaluate(new(9, 45), bars, Direction.Sell).Permitted);
    }

    [Fact]
    public void MissingOpeningGapAndUnfinishedBarsAreNotEvidenceOfRotation()
    {
        var bars = Rotation();
        Assert.False(MorningOpeningContextPolicy.Evaluate(new(9,45), bars, Direction.Sell).Permitted);
        Assert.False(MorningOpeningContextPolicy.Evaluate(new(9,45), bars.Skip(1).ToArray(), Direction.Sell).Applies);
        Assert.False(MorningOpeningContextPolicy.Evaluate(new(9,45), bars.Where((_, i) => i != 17).ToArray(), Direction.Sell).Applies);
        Assert.False(MorningOpeningContextPolicy.Evaluate(new(9,44), bars, Direction.Sell).Applies);
        Assert.False(MorningOpeningContextPolicy.Evaluate(new(9,45), bars, Direction.Sell, 300).Applies);
    }

    [Fact]
    public void AcceptedLocalReversalIsNotBlockedByOpeningDirection()
    {
        var bars = Rotation();
        // Broad initial auction; subsequent narrow range, then accepted breakdown,
        // still above the session open and inside the initial range.
        for (var i = 15; i < 28; i++)
            bars[i] = bars[i] with { Open = 114m, High = 116m, Low = 112m, Close = 114m };
        // AcceptedBreak uses the last22 candles; retain opening auction only in
        // initial15 reference, beyond that local lookback.
        bars = bars.Concat(Enumerable.Range(30, 15).Select(i => bars[20] with
            { OpenTimeUtc = bars[0].OpenTimeUtc.AddMinutes(i) })).ToArray();
        for (var i = 23; i < 43; i++)
            bars[i] = bars[i] with { Open = 114m, High = 116m, Low = 112m, Close = 114m };
        bars[^2] = bars[^2] with { Open = 113m, High = 113m, Low = 110m, Close = 111m };
        bars[^1] = bars[^1] with { Open = 111m, High = 111m, Low = 109m, Close = 110m };
        var result = MorningOpeningContextPolicy.Evaluate(new(10,0), bars, Direction.Sell);
        Assert.True(result.Applies);
        Assert.True(result.Permitted);
    }
}
