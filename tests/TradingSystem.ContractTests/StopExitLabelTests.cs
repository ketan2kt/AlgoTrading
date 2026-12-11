using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.ContractTests;

public sealed class StopExitLabelTests
{
    [Theory]
    [InlineData("sensex", Direction.Buy, 95, "StopLossHit", "Trail SL")]
    [InlineData("bank-nifty", Direction.Buy, 95, "StopLossHit", "Trail SL")]
    [InlineData("nifty", Direction.Buy, 95, "StopLossHit", "Trail SL")]
    [InlineData("sensex", Direction.Buy, 90, "StopLossHit", null)]
    [InlineData("bank-nifty", Direction.Buy, 90, "BankNiftyConfirmedTrail", "Trail SL")]
    [InlineData("sensex", Direction.Buy, 115, "ManualExit", null)]
    [InlineData("sensex", Direction.Buy, 115, "TargetHit", null)]
    [InlineData("sensex", Direction.Sell, 105, "StopLossHit", "Trail SL")]
    public void UsesExecutedStopReasonAndActualDirection(string market, Direction direction, int finalStop, string reason, string? expected)
    {
        var start = DateTimeOffset.UnixEpoch;
        var position = new MarketPaperPosition(Guid.NewGuid(), market, Guid.NewGuid(), Guid.NewGuid(),
            "test", direction, 20, 100, direction == Direction.Buy ? 90 : 110, 120, start);
        position.Mark(110, finalStop, start.AddMinutes(1));
        Assert.Null(StopExitLabel.ForPosition(position));
        position.Close(92, 5, reason, start.AddMinutes(2));
        Assert.Equal(expected, StopExitLabel.ForPosition(position));
        Assert.Equal(reason, position.Status);
    }

    [Fact]
    public void LegacyNiftyRequiresTwoDistinctCommittedLevelsByExitNotPartialOrBrokerAck()
    {
        var id = Guid.NewGuid(); var close = DateTimeOffset.UnixEpoch.AddMinutes(2);
        StopComparison.Point P(int seconds, decimal price, int size, StopComparison.Kind type = StopComparison.Kind.Desired)
            => new(id, close.AddSeconds(seconds), type, price, size);
        StopComparison.Point[] old = [P(-60,90,100), P(-15,90,60), P(-10,105,60,StopComparison.Kind.Ack), P(1,104,60)];
        Assert.Null(StopExitLabel.ForNifty("StopLoss", close, old));
        Assert.Null(StopExitLabel.ForNifty("StopLoss", close, []));
        var raised = old.Append(P(-5,94,60)).Reverse();
        Assert.Equal("Trail SL", StopExitLabel.ForNifty("StopLoss", close, raised));
        Assert.Null(StopExitLabel.ForNifty("ManualExit", close, raised));
    }
}
