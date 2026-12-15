using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class DecemberEntryStructureTests
{
    private static StrategyPriceBar[] Chart(string key, bool mirrored = false)
    {
        using var file = typeof(DecemberEntryStructureTests).Assembly.GetManifestResourceStream(
            "TradingSystem.UnitTests.RegressionFixtures.dec11-entry-structure.json")!;
        using var doc = JsonDocument.Parse(file);
        var sample = doc.RootElement.GetProperty(key);
        var start = sample.GetProperty("start").GetDateTimeOffset();
        var reference = sample.GetProperty("base").GetDecimal();
        return sample.GetProperty("ohlc").EnumerateArray().Select((x, i) =>
        {
            var p = x.EnumerateArray().Select(v => v.GetDecimal() / 100m).ToArray();
            return mirrored
                ? new StrategyPriceBar(start.AddMinutes(i), reference-p[0], reference-p[2], reference-p[1], reference-p[3])
                : new StrategyPriceBar(start.AddMinutes(i), reference+p[0], reference+p[1], reference+p[2], reference+p[3]);
        }).ToArray();
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SensexDoesNotInventAnEarlierTouchAndDoesNotChangeFirstEntries(bool mirror)
    {
        var bars = Chart("sensex_dec", mirror);
        var side = mirror ? Direction.Sell : Direction.Buy;
        var opened = DateTimeOffset.Parse("2026-12-11T14:03:29+05:30", System.Globalization.CultureInfo.InvariantCulture);
        var exited = DateTimeOffset.Parse("2026-12-11T14:10:05+05:30", System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(StructuralReentryPolicy.Evaluate(bars, side, exited, true).Permitted);
        Assert.False(StructuralReentryPolicy.EvaluateSensex(bars, side, exited, true, opened, 60).Permitted);
        Assert.True(StructuralReentryPolicy.EvaluateSensex(bars, side, exited, true, null, 60).Permitted);
        Assert.True(StructuralReentryPolicy.EvaluateSensex(bars, side, null, true, null, 60).Permitted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SensexRetainsAcceptedContinuationPastLastPositionsRange(bool mirror)
    {
        var bars = Chart("sensex_nov", mirror);
        var opened = DateTimeOffset.Parse("2026-11-11T13:31:04+05:30", System.Globalization.CultureInfo.InvariantCulture);
        var exited = DateTimeOffset.Parse("2026-11-11T13:31:35+05:30", System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(StructuralReentryPolicy.EvaluateSensex(bars, mirror ? Direction.Buy : Direction.Sell,
            exited, true, opened, 60).Permitted);
    }

}
