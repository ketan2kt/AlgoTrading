using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class HeldBaseConfirmationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedHeldBaseCanConfirmAnExistingCandidateBeforeNextFiveMinuteBucket(bool mirror)
    {
        var bars = Recorded("2026-12-03", mirror);
        var direction = mirror ? Direction.Buy : Direction.Sell;
        Assert.Equal(direction, SharedMarketContextPolicy.Analyze(bars).Direction);
        var slow = MiddayChopConfirmationPolicy.EvaluateObservedPath(bars, direction, 60);
        Assert.True(slow.Applies);
        Assert.False(slow.Permitted);
        Assert.False(slow.ConfirmationInvalidated);
        Assert.Equal(direction, EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars).Direction);
        var gate = BankIndexPreQuoteGatePolicy.Evaluate(bars, [], direction, 35.582142857142856m,
            bars.Take(3).Max(b => b.High), bars.Take(3).Min(b => b.Low));
        Assert.NotEqual("ChopConfirmationRejected", gate.RejectionOutcome);
        Assert.Equal(direction, EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReclaimInsideSupportingFiveMinuteCandleIsNotEnough(bool mirror)
    {
        var bars = Recorded("2026-11-11", mirror);
        var direction = mirror ? Direction.Sell : Direction.Buy;
        Assert.Equal(direction, SharedMarketContextPolicy.Analyze(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars).Direction);
        var gate = BankIndexPreQuoteGatePolicy.Evaluate(bars, [], direction, 100m,
            bars.Take(3).Max(b => b.High), bars.Take(3).Min(b => b.Low));
        Assert.False(gate.Permitted);
        Assert.Equal("ChopConfirmationRejected", gate.RejectionOutcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CannotAnticipateTheCompletedReclaim(bool mirror)
    {
        var bars = Recorded("2026-12-03", mirror);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars[..^1]).Direction);
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("duplicate")]
    [InlineData("invalid-ohlc")]
    [InlineData("zero-price")]
    [InlineData("wrong-cadence")]
    public void InvalidOrDiscontinuousPatternCannotBypassConfirmation(string fault)
    {
        var bars = Recorded("2026-12-03", false);
        bars[^3] = fault switch
        {
            "gap" => bars[^3] with { OpenTimeUtc = bars[^3].OpenTimeUtc.AddSeconds(1) },
            "duplicate" => bars[^3] with { OpenTimeUtc = bars[^4].OpenTimeUtc },
            "invalid-ohlc" => bars[^3] with { High = bars[^3].Low - 1m },
            "zero-price" => bars[^3] with { Close = 0m },
            _ => bars[^3] with { OpenTimeUtc = bars[^3].OpenTimeUtc.AddSeconds(30) }
        };
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars).Direction);
    }

    [Fact]
    public void DoesNotCreateASignalWithoutExistingContext()
    {
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim([]).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(
            Recorded("2026-12-03", false).TakeLast(14).ToArray()).Direction);
        Assert.Throws<ArgumentNullException>(() => EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(null!));
    }

    private static StrategyPriceBar[] Recorded(string day, bool mirror)
    {
        using var stream = typeof(HeldBaseConfirmationTests).Assembly.GetManifestResourceStream(
            "TradingSystem.UnitTests.RegressionFixtures.entry-held-base-confirmation-202612.json")!;
        using var doc = JsonDocument.Parse(stream);
        var bars = doc.RootElement.EnumerateArray().Single(x => x.GetProperty("day").GetString() == day)
            .GetProperty("bars").EnumerateArray().Select(b => new StrategyPriceBar(b[0].GetDateTimeOffset(),
                b[1].GetDecimal(), b[2].GetDecimal(), b[3].GetDecimal(), b[4].GetDecimal())).ToArray();
        return !mirror ? bars : bars.Select(b => b with { Open = 150000m - b.Open,
            High = 150000m - b.Low, Low = 150000m - b.High, Close = 150000m - b.Close }).ToArray();
    }
}
