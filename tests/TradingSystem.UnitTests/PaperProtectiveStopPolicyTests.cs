using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class PaperProtectiveStopPolicyTests
{
    [Theory]
    [InlineData(Direction.Buy, 100, 90, 90, 100.55, false, "InitialRisk")]
    [InlineData(Direction.Buy, 100, 90, 97, 100.55, false, "RiskReduced")]
    [InlineData(Direction.Buy, 161.15, 145, 161.70, 161.70, false, "BreakEven")]
    [InlineData(Direction.Buy, 100, 90, 107, 100.55, false, "ProfitLocked")]
    [InlineData(Direction.Buy, 100, 90, 120, 100.55, true, "Trailing")]
    [InlineData(Direction.Sell, 100, 110, 99.45, 99.45, false, "BreakEven")]
    [InlineData(Direction.Sell, 100, 110, 93, 99.45, false, "ProfitLocked")]
    public void ProtectionStageSeparatesCostRecoveryFromLockedProfit(Direction direction,
        decimal entry, decimal initial, decimal stop, decimal netBreakEven, bool trail, string expected) =>
        Assert.Equal(expected, PaperProtectiveStopPolicy.ProtectionStage(
            direction, entry, initial, stop, netBreakEven, trail));

    [Fact]
    public void ExecutableTrailCannotGiveBackAnAlreadyRecordedStop()
    {
        Assert.Equal(112.55m, PaperProtectiveStopPolicy.ExecutableTrail(Direction.Buy, 112.589m, 110m, .05m));
        Assert.Equal(112.55m, PaperProtectiveStopPolicy.ExecutableTrail(Direction.Buy, 110m, 112.55m, .05m));
        Assert.Equal(98.15m, PaperProtectiveStopPolicy.ExecutableTrail(Direction.Sell, 98.11m, 101m, .05m));
    }
    [Theory]
    [InlineData(Direction.Buy, 90, 108, 104)]
    [InlineData(Direction.Buy, 90, 116, 111.2)]
    [InlineData(Direction.Sell, 110, 92, 96)]
    public void ProgressiveLockScalesWithPeakAfterActivation(Direction direction,
        decimal initialStop, decimal extreme, decimal expected) =>
        Assert.Equal(expected, PaperProtectiveStopPolicy.Calculate(direction,
            100m, initialStop, extreme, .5m, 1.25m, .65m, .2m));

    [Theory]
    [InlineData(Direction.Buy, 100, 95, 100, 120, 101.25)]
    [InlineData(Direction.Sell, 100, 105, 100, 120, 98.75)]
    public void CostFloorProtectsAPositiveNetExit(Direction direction, decimal entry,
        decimal currentStop, int quantity, decimal costs, decimal expected) =>
        Assert.Equal(expected, PaperProtectiveStopPolicy.ProtectNetProfit(direction,
            entry, currentStop, quantity, costs));

    [Theory]
    [InlineData(109, 90)]
    [InlineData(110, 100)]
    [InlineData(125, 115)]
    public void LongPositionMovesFromInitialToBreakEvenAndTrailing(decimal highWater, decimal expected) =>
        Assert.Equal(expected, PaperProtectiveStopPolicy.Calculate(Direction.Buy,
            100, 90, highWater, 1, 1));

    [Fact]
    public void ProtectiveStopNeverMovesBackward() =>
        Assert.Equal(115, PaperProtectiveStopPolicy.Calculate(Direction.Buy,
            100, 90, 125, 1, 1));

    [Theory]
    [InlineData(108.99, 90)]
    [InlineData(109, 108)]
    [InlineData(110, 108)]
    public void LongPositionLocksPointEightRBeforeOneRTarget(decimal highWater, decimal expected) =>
        Assert.Equal(expected, PaperProtectiveStopPolicy.Calculate(Direction.Buy,
            100, 90, highWater, 1, 1, 0.9m, 0.8m));

    [Fact]
    public void ShortPositionLocksSymmetricProfit() =>
        Assert.Equal(92, PaperProtectiveStopPolicy.Calculate(Direction.Sell,
            100, 110, 91, 1, 1, 0.9m, 0.8m));

    [Fact]
    public void PeakProfitLockStrengthensByRiskMultiple()
    {
        var cases = new (decimal PeakR, decimal LockedFraction)[]
        {
            (.89m, .50m),
            (.90m, .65m),
            (1m, .65m),
            (1.5m, .70m),
            (2.5m, .75m)
        };

        foreach (var (peakR, lockedFraction) in cases)
            Assert.Equal(lockedFraction, PaperProtectiveStopPolicy.PeakProfitLockFraction(peakR));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NiftyEarlyFloorYieldsToTheStrongerStandardLockIncludingRunners(bool runner)
    {
        var plan = ProfessionalExitPolicy.For(ProfessionalTradeRegime.Directional);
        decimal Stop(decimal mark) => PaperProtectiveStopPolicy.CalculateNetProtected(
            Direction.Buy, 217.90m, 196.10m, mark, plan, true, true, 650, 650, "NSE", runner,
            PaperProtectiveStopPolicy.NiftyMinimumPeakGainLockFraction);
        Assert.Equal(196.10m, Stop(223.30m));
        Assert.Equal(223.30m, Stop(228.79m));
        Assert.Equal(225.53m, Stop(228.80m));
        Assert.Equal(227.84m, Stop(232.10m));
    }

    [Fact]
    public void NearOneRWinnerProtectsSixtyFivePercentWithoutUsingCurrencyThreshold()
    {
        // 29 October Nifty example: entry 189.70, initial risk 19.00,
        // observed peak 207.30 (0.926R). The same calculation applies to Sensex.
        var stop = PaperProtectiveStopPolicy.Calculate(Direction.Buy,
            189.70m, 170.70m, 207.30m, .50m, 1.25m, .65m, .20m);

        Assert.Equal(201.14m, stop);
    }

    [Fact]
    public void SharedNetProtectedStopMatchesProductionSequence()
    {
        var plan = ProfessionalExitPolicy.For(ProfessionalTradeRegime.Directional);
        var original = PaperProtectiveStopPolicy.Calculate(Direction.Buy,
            200m, 180m, 225m, plan.BreakEvenTriggerR,
            plan.TrailDistanceR, plan.ProfitLockTriggerR, plan.ProfitLockR);
        var costs = PaperTradingCostModel.CalculateOptionCharges([
            new(PaperOptionTransactionSide.Buy, 200m, 150),
            new(PaperOptionTransactionSide.Sell, Math.Max(.05m, original), 150)
        ]).Total;
        original = PaperProtectiveStopPolicy.ProtectNetProfit(Direction.Buy,
            200m, original, 75, costs);

        var shared = PaperProtectiveStopPolicy.CalculateNetProtected(
            Direction.Buy, 200m, 180m, 225m, plan, true, true,
            150, 75, "NSE");

        Assert.Equal(original, shared);
    }

    [Theory]
    [InlineData(Direction.Buy, 100, 110, 90, 108)]
    [InlineData(Direction.Sell, 100, 90, 110, 92)]
    public void ConfirmedReversalLocksEightyPercentOfOpenProfit(Direction direction,
        decimal entry, decimal current, decimal existingStop, decimal expected) =>
        Assert.Equal(expected, PaperProtectiveStopPolicy.ProtectReversalProfit(
            direction, entry, current, existingStop, 0.8m));
}
