using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class NiftyClosedMinuteRefreshTests
{
    [Fact]
    public void BothMarketsCanImportAll375ClosedMinutesWithoutPollingAfterTheFinalMinute()
    {
        var open = new DateTimeOffset(2026, 12, 15, 9, 15, 0, TimeSpan.FromMinutes(330));
        foreach (var market in new[] { TradingMarketCatalog.Nifty, TradingMarketCatalog.Sensex })
        {
            var gate = new NiftyClosedMinuteRefresh(4);
            var closes = new List<DateTimeOffset>();
            for (int second = -1; second <= 376 * 60; second++)
            {
                var at = open.AddSeconds(second);
                if (!GrowwSensexFuturesMarketDataService.MinuteDue(market, at, out var final) ||
                    !gate.Begin(at, "Groww")) continue;
                Assert.Equal(second >= 375 * 60, final);
                closes.Add(NiftyClosedMinuteRefresh.CloseAt(at));
                gate.Confirm();
            }
            Assert.Equal(Enumerable.Range(1, 375).Select(i => open.AddMinutes(i)), closes);
            Assert.False(GrowwSensexFuturesMarketDataService.MinuteDue(market, open.AddDays(4).AddMinutes(375), out _));
        }
    }

    [Fact]
    public void PreviousMinutePollingDoesNotDelayTheNextSignalAndLatePublicationGetsOneRetry()
    {
        var close = new DateTimeOffset(2026,12,9,8,5,0,TimeSpan.Zero);
        var gate = new NiftyClosedMinuteRefresh();
        Assert.True(gate.Begin(close.AddSeconds(-4), "Upstox"));
        gate.Confirm();
        Assert.False(gate.Begin(close, "Upstox"));
        Assert.True(gate.Begin(close.AddSeconds(2), "Upstox"));
        Assert.False(gate.Begin(close.AddSeconds(3), "Upstox"));
        Assert.True(gate.Begin(close.AddSeconds(17), "Upstox"));
        Assert.False(gate.Begin(close.AddSeconds(24), "Upstox"));
        gate.Confirm();
        Assert.False(gate.Begin(close.AddSeconds(36), "Upstox"));
        Assert.True(gate.Begin(close.AddMinutes(1).AddSeconds(1), "Upstox"));
    }

    [Fact]
    public void ProviderSwitchDoesNotInheritAnotherProvidersCompletedPair()
    {
        var gate = new NiftyClosedMinuteRefresh();
        var at = new DateTimeOffset(2026,12,9,8,5,2,TimeSpan.Zero);
        Assert.True(gate.Begin(at, "Groww"));
        gate.Confirm();
        Assert.True(gate.Begin(at.AddSeconds(2), "Upstox"));
        Assert.False(gate.Begin(at.AddSeconds(3), "Groww"));
        Assert.False(gate.Begin(at.AddSeconds(4), "Upstox"));
        Assert.True(gate.Begin(at.AddSeconds(17), "Upstox"));
        Assert.False(gate.Begin(at.AddSeconds(18), "Groww"));
        Assert.False(gate.Begin(at.AddSeconds(34), "Upstox"));
    }
}
