using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.IntegrationTests;

public sealed class NiftyForecastHistoryTests
{
    [Fact]
    public void UsesOnlyEarlierBarsFromTheSelectedProvider()
    {
        var end = DateTimeOffset.Parse("2026-10-06T04:15:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var b = new GrowwHistoricalCandle("2026-10-06T09:44:00", 91, 93, 89, 92, 750, 10000);
        var bars = new GrowwHistoricalCandles([b, b with { SourceTimestamp = "2026-10-06T09:45:00", Close = 93 }], null, 1);
        var chain = new Dictionary<(int, bool, int), NiftyForecastLeg>();
        Assert.False(AutomatedPaperTradingService.AddForecastBars(chain, bars, "Upstox", end, 0, true));
        Assert.True(AutomatedPaperTradingService.AddForecastBars(chain, bars, "Groww", end, 0, true));
        Assert.Equal(92, Assert.Single(chain).Value.Close);
        Assert.False(AutomatedPaperTradingService.AddForecastBars(chain, bars, "Groww", end, 0, true));
    }
}
