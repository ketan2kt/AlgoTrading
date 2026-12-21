using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class NiftyForecastTests
{
    private static NiftyForecastInput Reference(int index)
    {
        var assembly = typeof(NiftyForecastTests).Assembly;
        using var stream = assembly.GetManifestResourceStream(
            assembly.GetManifestResourceNames().Single(x => x.EndsWith("nifty-forecast.json", StringComparison.Ordinal)));
        using var data = JsonDocument.Parse(stream!);
        var row = data.RootElement[index];
        var open = DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("d").GetInt64());
        decimal[][] Rows(string field) => row.GetProperty(field).Deserialize<decimal[][]>()!;
        StrategyPriceBar[] Bars(string field) => Rows(field).Select((x, i) =>
            new StrategyPriceBar(open.AddMinutes(i), x[0], x[1], x[2], x[3], x[4])).ToArray();
        return new(Bars("n"), Bars("s"), Rows("h").Select(x => new NiftyForecastDay(x[0], x[1], x[2], x[3])).ToArray(),
            row.GetProperty("prior").GetDecimal(), row.GetProperty("e").GetInt32(), row.GetProperty("k").GetDecimal(),
            Rows("b").ToDictionary(x => ((int)x[0], x[1] > 0, (int)x[2]), x => new NiftyForecastLeg(x[3], (long)x[4], x[5])));
    }

    [Theory]
    [InlineData(0, "Tilt", Direction.Sell, 0d)]
    [InlineData(1, "Interest", Direction.Buy, 0d)]
    [InlineData(2, "Payoff", Direction.Buy, .1415177547)]
    [InlineData(3, "Payoff", Direction.Sell, .1293159586)]
    public void MatchesArchivedDecision(int index, string source, Direction side, double expected)
    {
        var input = Reference(index);
        var pick = Assert.IsType<NiftyForecastPick>(NiftyForecastPolicy.Select(input));
        Assert.Equal(source, pick.Source);
        Assert.Equal(side, pick.Side);
        Assert.Equal(expected == 0 ? NiftyForecastPolicy.Interest : NiftyForecastPolicy.Forecast, pick.Id);
        if (expected != 0) Assert.Equal(expected, pick.Value, 8);
    }

    [Fact]
    public void RequiresClosedSynchronizedBarsAndMatchedContracts()
    {
        var x = Reference(2);
        Assert.Null(NiftyForecastPolicy.Select(x with { Strike = x.Strike + 50 }));
        Assert.Null(NiftyForecastPolicy.Select(x with { DaysToExpiry = 0 }));
        Assert.Null(NiftyForecastPolicy.Select(x with { PriorDays = x.PriorDays[..^1] }));
        var chain = x.Chain.ToDictionary();
        chain.Remove((0, false, 0));
        Assert.Null(NiftyForecastPolicy.Select(x with { Chain = chain }));
        x.Sensex[3] = x.Sensex[2];
        Assert.Null(NiftyForecastPolicy.Select(x));
    }


    [Fact]
    public void EnforcesSpacingAndDailyLimits()
    {
        var t = DateTimeOffset.UnixEpoch;
        Assert.True(NiftyForecastPolicy.CanEnter(8, 2, 0, true, t.AddSeconds(59), t.AddMinutes(6)));
        Assert.False(NiftyForecastPolicy.CanEnter(8, 2, 1, true, t, t.AddMinutes(6)));
        Assert.True(NiftyForecastPolicy.CanEnter(8, 2, 1, false, t, t.AddMinutes(6)));
        Assert.False(NiftyForecastPolicy.CanEnter(9, 2, 1, false, null, t));
        Assert.False(NiftyForecastPolicy.CanEnter(4, 3, 0, false, null, t));
        Assert.False(NiftyForecastPolicy.CanEnter(1, 0, 0, false, t, t.AddMinutes(5)));
    }

    [Fact]
    public void StopsAndEmergencyControlsTakePriorityOverHoldingUntilCutoff()
    {
        static PaperExitReason Exit(decimal bid, int minute, bool manual = false, bool kill = false) =>
            NiftyForecastPolicy.Exit(bid, 90, 110, new(15, minute), new(15, 25), true, manual, kill);
        Assert.Equal(PaperExitReason.None, Exit(150, 14));
        Assert.Equal(PaperExitReason.StopLoss, Exit(89, 14));
        Assert.Equal(PaperExitReason.ManualExit, Exit(150, 14, manual: true));
        Assert.Equal(PaperExitReason.EmergencyKillSwitch, Exit(150, 14, kill: true));
        Assert.Equal(PaperExitReason.ForcedIntradayExit, Exit(150, 15));
    }
}
