using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class NiftyClosedMinuteRefreshTests
{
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
