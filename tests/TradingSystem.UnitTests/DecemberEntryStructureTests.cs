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
    public void BankMiddayRejectionExpiresOnlyAfterAcceptedRangeAndConfirmedResumption(bool mirror)
    {
        var bars = Chart("bank_dec", mirror);
        var side = mirror ? Direction.Sell : Direction.Buy;
        var anchor = Array.FindIndex(bars, b => b.OpenTimeUtc.TimeOfDay == new TimeSpan(12, 14, 0));
        Assert.True(anchor >= 4);
        var reclaim = anchor + 13; // 12:27 close becomes known at 12:28 IST.
        for (var end = anchor; end < reclaim; end++)
            Assert.False(BankNiftyPullbackOpportunityPolicy.NewLegAfterRejectedBalance(bars, side, anchor, end));
        var prefix = bars[..(reclaim + 1)];
        Assert.True(BankNiftyPullbackOpportunityPolicy.NewLegAfterRejectedBalance(prefix, side, anchor, reclaim));
        var noPause = prefix.ToArray();
        noPause[^2] = noPause[^2] with { Open = noPause[^2].Close };
        Assert.False(BankNiftyPullbackOpportunityPolicy.NewLegAfterRejectedBalance(noPause, side, anchor, reclaim));
        var gap = prefix.Where((_, i) => i != reclaim - 5).ToArray();
        Assert.False(BankNiftyPullbackOpportunityPolicy.NewLegAfterRejectedBalance(gap, side, anchor, reclaim - 1));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BankKeepsTheNovemberReversalFromANewSessionExtreme(bool mirror)
    {
        var bars = Chart("bank_nov_turn", mirror);
        var side = mirror ? Direction.Buy : Direction.Sell;
        var start = bars[0].OpenTimeUtc;
        var priorEntry = start.AddMinutes(140).AddSeconds(4); // 11:35
        var priorExit = start.AddMinutes(146).AddSeconds(2);
        var now = start.AddMinutes(161).AddSeconds(6);
        Assert.False(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(bars, side, 60, now,
            priorEntry, priorExit, "momentum-breakout").Permitted);
        Assert.True(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(bars, side, 60, now,
            priorEntry, priorExit, EarlyContinuationEntryPolicy.Strategy).Permitted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BankCountertrendRetryNeedsFreshEvidenceButIndependentRoutesAreUnaffected(bool mirror)
    {
        var bars = Chart("bank_dec", mirror);
        var side = mirror ? Direction.Buy : Direction.Sell;
        var opened = DateTimeOffset.Parse("2026-12-11T13:50:45+05:30", System.Globalization.CultureInfo.InvariantCulture);
        var exited = DateTimeOffset.Parse("2026-12-11T14:00:07+05:30", System.Globalization.CultureInfo.InvariantCulture);
        var now = DateTimeOffset.Parse("2026-12-11T14:35:03+05:30", System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(bars, side, 60, now,
            opened, exited, "momentum-breakout").Permitted);
        Assert.True(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(bars, side, 60, now,
            opened, exited, "bank-range-edge-rejection").Permitted);
        // With the 14:35 put rejected, 13:50 is still the last losing attempt.
        var later = now.AddMinutes(20);
        Assert.False(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(bars, side, 60, later,
            opened, exited, EarlyContinuationEntryPolicy.Strategy).Permitted);
        Assert.True(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(bars[10..], side, 60, later,
            opened, exited, EarlyContinuationEntryPolicy.Strategy).Permitted);
        Assert.True(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(bars, side, 60, now,
            null, null, "momentum-breakout").Permitted);
        var incomplete = bars.Where(b => b.OpenTimeUtc != opened.AddSeconds(-45)).ToArray();
        Assert.True(BankNiftyEntryStructurePolicy.CheckFailedCountertrendRetry(incomplete, side, 60, now,
            opened, exited, "momentum-breakout").Permitted);
    }
}
