using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class IntradayProfitProtectionTests
{
    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public void RecordedPeAndCePeaksProtectMoreThanFeesBeforeTheOldTrigger(int lots)
    {
        var range = ProfessionalExitPolicy.For(ProfessionalTradeRegime.Range);
        var nifty = PaperProtectiveStopPolicy.CalculateNetProtected(Direction.Buy,
            127.10m, 114.35m, 133.85m, range, true, true, 65 * lots, 65 * lots, "NSE",
            minimumPeakGainLockFraction: PaperProtectiveStopPolicy.NiftyMinimumPeakGainLockFraction);
        Assert.Equal(130.45m, nifty);
        var sensex = MarketOptionPositionPolicy.ProtectedStop(Direction.Buy,
            796.10m, 79.60m, 819.85m, 716.50m, 25 * lots, range, "BSE");
        Assert.Equal(807.95m, sensex);
        Assert.Equal(sensex, MarketOptionPositionPolicy.ProtectedStop(Direction.Buy,
            796.10m, 79.60m, 797m, sensex, 25 * lots, range, "BSE"));
    }

    [Fact]
    public void EarlyLockNeedsSufficientMovementAndCostsAndRespectsDisabledTrailing()
    {
        var plan = ProfessionalExitPolicy.For(ProfessionalTradeRegime.Range);
        decimal Floor(decimal price, int units, bool trail = true) =>
            PaperProtectiveStopPolicy.CalculateNetProtected(Direction.Buy, 100, 90,
                price, plan, true, trail, units, units, "NSE");
        Assert.Equal(90, Floor(102.45m, 650));
        Assert.Equal(90, Floor(102.50m, 1));
        Assert.Equal(90, Floor(102.50m, 650, false));
        Assert.Equal(101.25m, Floor(102.50m, 650));
        Assert.Equal(104m, Floor(108m, 650));
        Assert.Equal(90m, PaperProtectiveStopPolicy.CalculateNetProtected(Direction.Buy, 100, 90,
            112, plan, false, false, 650, 650, "NSE"));
        Assert.Equal(101.25m, PaperProtectiveStopPolicy.CalculateNetProtected(Direction.Buy, 100, 90,
            102.50m, plan, false, true, 650, 650, "NSE"));
    }
}
