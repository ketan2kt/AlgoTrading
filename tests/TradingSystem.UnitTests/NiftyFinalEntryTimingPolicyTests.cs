using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using System.Text.Json;

namespace TradingSystem.UnitTests;

public sealed class NiftyFinalEntryTimingPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 3, 45, 0, TimeSpan.Zero);

    [Fact]
    public void RecordedMonthRejectsOnlyDelayedLoserAndRetainsEveryRecordedWinner()
    {
        var assembly = typeof(NiftyFinalEntryTimingPolicyTests).Assembly;
        using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames()
            .Single(name => name.EndsWith("nifty-final-entry-timing-20261130.json", StringComparison.Ordinal)))!;
        using var document = JsonDocument.Parse(stream);
        Assert.Equal(97, document.RootElement.GetArrayLength());
        var rejected = 0;
        var baselineNet = 0m;
        var retainedNet = 0m;
        foreach (var row in document.RootElement.EnumerateArray())
        {
            var decisionAt = row.GetProperty("signal_at").GetDateTimeOffset();
            var fillAt = row.GetProperty("entry_at").GetDateTimeOffset();
            var direction = row.GetProperty("symbol").GetString()!.EndsWith("CE", StringComparison.Ordinal)
                ? Direction.Buy : Direction.Sell;
            var bars = row.GetProperty("bars").EnumerateArray().Select(bar => new StrategyPriceBar(
                bar.GetProperty("openTimeUtc").GetDateTimeOffset(), bar.GetProperty("open").GetDecimal(),
                bar.GetProperty("high").GetDecimal(), bar.GetProperty("low").GetDecimal(),
                bar.GetProperty("close").GetDecimal())).ToArray();
            if (bars.Length > 0)
                Assert.True(FirstEntryTimingPolicy.Evaluate(bars.Where(bar =>
                    bar.OpenTimeUtc.AddMinutes(1) <= decisionAt).ToArray(), direction).Permitted);
            var result = NiftyFinalEntryTimingPolicy.Evaluate(decisionAt, fillAt, 60, bars, direction);
            Assert.Equal(row.GetProperty("permitted").GetBoolean(), result.Permitted);
            var net = decimal.Parse(row.GetProperty("net").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            baselineNet += net;
            if (result.Permitted) retainedNet += net;
            if (!result.Permitted)
            {
                rejected++;
                Assert.Equal("-9810.08", row.GetProperty("net").GetString());
                // Same rejected fill, measured against preceding volatility;
                // the refreshed trigger no longer changes its own denominator.
                Assert.InRange(result.AtrExtension, .7083m, .7084m);
            }
        }
        Assert.Equal(1, rejected);
        // Matched-entry accounting only: this is not replacement-trade/portfolio P&L.
        Assert.Equal(47718.25m, baselineNet);
        Assert.Equal(57528.33m, retainedNet);
    }

    [Fact]
    public void SameCompletedCandleDoesNotNeedAnotherReadOrTighterRules()
    {
        var decision = Start.AddMinutes(15);
        Assert.False(NiftyFinalEntryTimingPolicy.RequiresRefresh(decision, decision.AddSeconds(59), 60));
        Assert.True(NiftyFinalEntryTimingPolicy.Evaluate(decision, decision.AddSeconds(59),
            60, [], Direction.Buy).Permitted);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void RejectsNewlyExtendedCandleUsingExistingThresholds(Direction direction)
    {
        var original = Bars(15, direction);
        Assert.True(FirstEntryTimingPolicy.Evaluate(original, direction).Permitted);
        var next = direction == Direction.Buy
            ? new StrategyPriceBar(Start.AddMinutes(15), 102.8m, 103.2m, 101.2m, 103m)
            : new StrategyPriceBar(Start.AddMinutes(15), 97.2m, 98.8m, 96.8m, 97m);
        var final = NiftyFinalEntryTimingPolicy.Evaluate(Start.AddMinutes(15),
            Start.AddMinutes(16).AddSeconds(46), 60, [.. original, next], direction);
        Assert.False(final.Permitted);
        var expected = FirstEntryTimingPolicy.Evaluate([.. original, next], direction);
        Assert.Equal(expected.AtrExtension, final.AtrExtension);
        Assert.Equal(expected.ImpulseBodyAtr, final.ImpulseBodyAtr);
        Assert.Equal(expected.Reasons, final.Reasons);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void LongDelayDoesNotBlockAnEntryStillWithinBudget(Direction direction)
    {
        Assert.True(NiftyFinalEntryTimingPolicy.Evaluate(Start.AddMinutes(15),
            Start.AddMinutes(18).AddSeconds(20), 60, Bars(18, direction), direction).Permitted);
    }

    [Fact]
    public void MissingCompletedCandleCannotReuseOldApproval()
    {
        Assert.False(NiftyFinalEntryTimingPolicy.Evaluate(Start.AddMinutes(15),
            Start.AddMinutes(16), 60, Bars(15, Direction.Buy), Direction.Buy).Permitted);
    }

    [Fact]
    public void IfQueryCrossesAnotherBoundaryItMustNotApproveStaleResult()
    {
        var result = NiftyFinalEntryTimingPolicy.Evaluate(Start.AddMinutes(15),
            Start.AddMinutes(17), 60, Bars(16, Direction.Buy), Direction.Buy);
        Assert.False(result.Permitted);
    }

    [Fact]
    public void FutureBarsDoNotAffectFinalDecision()
    {
        var bars = Bars(16, Direction.Buy).Append(new StrategyPriceBar(
            Start.AddMinutes(16), 100m, 200m, 50m, 200m)).ToArray();
        Assert.True(NiftyFinalEntryTimingPolicy.Evaluate(Start.AddMinutes(15),
            Start.AddMinutes(16).AddSeconds(20), 60, bars, Direction.Buy).Permitted);
    }

    [Fact]
    public void InvalidClockAndIntervalFailClosed()
    {
        Assert.False(NiftyFinalEntryTimingPolicy.Evaluate(Start, Start.AddSeconds(-1), 60, [], Direction.Buy).Permitted);
        Assert.False(NiftyFinalEntryTimingPolicy.Evaluate(Start, Start, 0, [], Direction.Buy).Permitted);
    }

    private static StrategyPriceBar[] Bars(int count, Direction direction) =>
        Enumerable.Range(0, count).Select(i => new StrategyPriceBar(Start.AddMinutes(i),
            100m, 101m, 99m, 100m)).ToArray();
}
