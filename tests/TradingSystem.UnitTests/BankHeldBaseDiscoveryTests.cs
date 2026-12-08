using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class BankHeldBaseDiscoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreshFiveMinuteConfirmationDiscoversAHeldBaseBeforeTheLaggingEmaRoute(bool mirror)
    {
        var bars = Recorded(mirror);
        var direction = mirror ? Direction.Sell : Direction.Buy;
        Assert.Equal(direction, SharedMarketContextPolicy.Analyze(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars).Direction);
        Assert.Equal(direction, EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars).Direction);
        Assert.Null(IndexMomentumBreakoutPolicy.EvaluateBankNifty(Candles(bars)).Direction);
        var confirmation = MiddayChopConfirmationPolicy.ConfirmCompletedStructure(bars, direction, 60);
        Assert.True(confirmation.Permitted);
        Assert.Equal(bars[^1].OpenTimeUtc.AddMinutes(1), confirmation.ConfirmedAtUtc);
        var selected = BankNiftyEntrySelectionPolicy.Evaluate(Candles(bars));
        Assert.Equal(direction, selected.Direction);
        Assert.Equal(EarlyContinuationEntryPolicy.Strategy, selected.EntryRoute);
        Assert.Contains(selected.Reasons, r => r.Contains("multi-candle pullback"));
        Assert.Equal(bars[^1].OpenTimeUtc.AddMinutes(1), selected.Opportunity!.PatternAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewDiscoveryCannotBypassItsOwnAdmissionOrAnticipateTheReclaim(bool mirror)
    {
        var bars = Recorded(mirror);
        var rejected = BankNiftyEntrySelectionPolicy.Evaluate(Candles(bars), _ =>
            new(false, "RecordedRiskRejected", ["The unchanged gate rejected this opportunity."]));
        Assert.Null(rejected.Direction);
        Assert.Contains(rejected.Reasons, r => r.Contains("RecordedRiskRejected"));
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars[..^1]).Direction);
        var changed = bars.ToArray();
        changed[^1] = changed[^1] with { OpenTimeUtc = changed[^1].OpenTimeUtc.AddSeconds(1) };
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(changed).Direction);
    }

    private static Candle[] Candles(StrategyPriceBar[] bars) => bars.Select(b =>
        new Candle(Guid.NewGuid(), Guid.Empty, b.OpenTimeUtc, 60, b.Open, b.High, b.Low, b.Close, 0, "Fixture", null)).ToArray();

    private static StrategyPriceBar[] Recorded(bool mirror)
    {
        using var stream = typeof(BankHeldBaseDiscoveryTests).Assembly.GetManifestResourceStream(
            "TradingSystem.UnitTests.RegressionFixtures.bank-held-discovery-20261120.json")!;
        using var document = JsonDocument.Parse(stream);
        var start = document.RootElement.GetProperty("start").GetDateTimeOffset();
        return document.RootElement.GetProperty("ohlc").EnumerateArray().Select((row, index) =>
            mirror ? new StrategyPriceBar(start.AddMinutes(index), 150000m - row[0].GetDecimal(),
                150000m - row[2].GetDecimal(), 150000m - row[1].GetDecimal(), 150000m - row[3].GetDecimal()) :
                new StrategyPriceBar(start.AddMinutes(index), row[0].GetDecimal(), row[1].GetDecimal(),
                    row[2].GetDecimal(), row[3].GetDecimal())).ToArray();
    }
}
