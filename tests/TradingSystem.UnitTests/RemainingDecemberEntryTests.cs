using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class RemainingDecemberEntryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatureEmaCannotBorrowStrongThesisAfterAnUnresetImpulse(bool mirror)
    {
        var bars = Recorded("nifty-late", mirror);
        var direction = mirror ? Direction.Buy : Direction.Sell;
        Assert.True(FirstEntryTimingPolicy.HasUnresetImpulse(bars, direction));
        var structure = new MarketStructureQualitySnapshot(MarketStructureQualityState.MatureTrend,
            direction, .5m, .3m, .6m, 5m, 2m, .6m, false, ["mature"]);
        var result = PaperEntryQualityPolicy.Evaluate(structure, direction, "ema-pullback-continuation",
            true, .8m, 3m, true, bars);
        Assert.False(result.Permitted);
        Assert.Contains(result.Reasons, r => r.Contains("oversized impulse"));
        Assert.True(PaperEntryQualityPolicy.Evaluate(structure, direction, "intraday-range-breakout-retest",
            true, .8m, 3m, true, bars).Permitted);
    }

    [Theory]
    [InlineData("nifty-pullback-winner", false)]
    [InlineData("nifty-pullback-winner", true)]
    [InlineData("nifty-base-winner", false)]
    [InlineData("nifty-base-winner", true)]
    public void ActualEmaPullbackOrAcceptedHeldBaseResetsTheOpportunity(string name, bool mirror)
    {
        var direction = name == "nifty-base-winner" ? Direction.Buy : Direction.Sell;
        if (mirror) direction = direction == Direction.Buy ? Direction.Sell : Direction.Buy;
        Assert.False(FirstEntryTimingPolicy.HasUnresetImpulse(Recorded(name, mirror), direction));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingCandidateMayEscapeAnOppositeColourFiveMinuteRange(bool mirror)
    {
        var bars = Recorded("bank-earlier", mirror);
        var direction = mirror ? Direction.Buy : Direction.Sell;
        var priorFive = bars.GroupBy(b => b.OpenTimeUtc.ToUnixTimeSeconds() / 300)
            .Where(g => g.Count() == 5).OrderBy(g => g.Key).Last().OrderBy(b => b.OpenTimeUtc).ToArray();
        Assert.True(direction == Direction.Buy ? priorFive[^1].Close < priorFive[0].Open : priorFive[^1].Close > priorFive[0].Open);
        Assert.False(MiddayChopConfirmationPolicy.EvaluateObservedPath(bars, direction, 60).Permitted);
        Assert.Equal(direction, SharedMarketContextPolicy.Analyze(bars).Direction);
        Assert.Equal(direction, EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars).Direction);
        var gate = BankIndexPreQuoteGatePolicy.Evaluate(bars, [], direction, 35m,
            bars.Take(3).Max(b => b.High), bars.Take(3).Min(b => b.Low));
        Assert.NotEqual("ChopConfirmationRejected", gate.RejectionOutcome);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars[..^1]).Direction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CannotInferImpulseResetAcrossMissingBars(bool mirror)
    {
        var bars = Recorded("nifty-late", mirror);
        bars[^2] = bars[^2] with { OpenTimeUtc = bars[^2].OpenTimeUtc.AddSeconds(1) };
        Assert.False(FirstEntryTimingPolicy.HasUnresetImpulse(bars, mirror ? Direction.Buy : Direction.Sell));
    }

    private static StrategyPriceBar[] Recorded(string name, bool mirror)
    {
        using var stream = typeof(RemainingDecemberEntryTests).Assembly.GetManifestResourceStream(
            "TradingSystem.UnitTests.RegressionFixtures.entry-remaining-december-202612.json")!;
        using var doc = JsonDocument.Parse(stream);
        var bars = doc.RootElement.EnumerateArray().Single(x => x.GetProperty("name").GetString() == name)
            .GetProperty("bars").EnumerateArray().Select(b => new StrategyPriceBar(b[0].GetDateTimeOffset(),
                b[1].GetDecimal(), b[2].GetDecimal(), b[3].GetDecimal(), b[4].GetDecimal())).ToArray();
        return !mirror ? bars : bars.Select(b => b with { Open = 150000m - b.Open,
            High = 150000m - b.Low, Low = 150000m - b.High, Close = 150000m - b.Close }).ToArray();
    }
}
