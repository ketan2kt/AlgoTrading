using TradingSystem.Application.Broker;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using Action = TradingSystem.Infrastructure.Execution.AutomaticLiveExecutionService.StopAction;

namespace TradingSystem.ContractTests;

public sealed class GrowwStopRecoveryTests
{
    [Theory]
    [InlineData("NIFTY", "NSE", 65)]
    [InlineData("SENSEX", "BSE", 20)]
    public void OnlyVerifiedExposureCanRestoreAndOnlyExactEvidenceCanClose(string market, string exchange, int n)
    {
        var at = new DateTimeOffset(2026, 12, 16, 5, 0, 0, TimeSpan.Zero);
        var symbol = market + "DEC26CE";
        var contract = new Instrument(Guid.NewGuid(), exchange, symbol,
            InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, at);
        contract.UpdateBrokerMetadata("123", symbol, new(2026, 12, 31), 100, n, .05m);
        var i = new LiveExecutionIntent(Guid.NewGuid(), "MARKET_POSITION", Guid.NewGuid(), market, contract.Id,
            Direction.Buy, n, 100, 90, 120, "LE0123456789ABCDEF", at);
        i.Submitted("entry", at);
        i.Filled(n, 100);
        i.BeginProtection();
        var reference = AutomaticLiveExecutionService.ProtectionReference(i);
        var buy = new LiveAccountOrder("entry", i.ClientReference, symbol, exchange, "NRML", Direction.Buy, n, n, OrderState.Filled, at);
        var sell = new LiveAccountOrder("stop", reference, symbol, exchange, "NRML", Direction.Sell, n, 0, OrderState.BrokerAcknowledged, at, 90);
        var held = new LiveAccountPosition(symbol, exchange, "NRML", n);
        var account = new LiveAccountSnapshot([buy], [held], at);
        var open = new BrokerOrderSnapshot(reference, sell.Id, contract.Id, Direction.Sell, n, 0, null, sell.State, at);
        Action Check(LiveAccountSnapshot snapshot, BrokerOrderSnapshot? lookup = null) =>
            AutomaticLiveExecutionService.AssessInitialStop(i, contract, snapshot, lookup, at);

        Assert.Equal(Action.Restore, Check(account));
        Assert.Equal(Action.Hold, Check(account, open));
        Assert.Equal(Action.Hold, Check(account with { ObservedAt = at.AddSeconds(-6) }));
        Assert.Equal(Action.Hold, Check(account with { Orders = [] }));
        Assert.Equal(Action.Hold, Check(account with { Orders = [buy with { Reference = "other" }] }));
        Assert.Equal(Action.Hold, Check(account with { Positions = [] }));
        Assert.Equal(Action.Hold, Check(account with { Positions = [held with { Quantity = 2 * n }] }));
        Assert.Equal(Action.Hold, Check(account with { Positions = [held with { Quantity = -n }] }));
        Assert.Equal(Action.Hold, Check(account with { Orders = [buy, sell with { Reference = "manual" }] }));
        Assert.Equal(Action.Hold, Check(account with { Orders = [buy, sell with { Symbol = "other" }] }));
        Assert.Equal(Action.Hold, Check(account with { Orders = [buy, sell with { State = OrderState.Cancelled }] }));
        Assert.Equal(Action.Hold, Check(account with { Orders = [buy, sell with { Trigger = 85 }] }));
        var working = account with { Orders = [buy, sell] };
        Assert.Equal(Action.Hold, Check(working, open with { BrokerOrderId = "other" }));
        Assert.Equal(Action.Confirm, Check(working, open));
        var filled = open with { State = OrderState.Filled, FilledQuantity = n };
        var closed = account with { Orders = [buy, sell with { State = OrderState.Filled, Filled = n }], Positions = [] };
        Assert.Equal(Action.Hold, Check(closed));
        Assert.Equal(Action.Hold, Check(closed with { Positions = [held] }, filled));
        Assert.Equal(Action.Closed, Check(closed, filled));

        i.ReserveInitialStopRecovery();
        Assert.Equal(Action.Hold, Check(account));
        Assert.Equal(Action.Confirm, Check(working, open));
        Assert.Throws<InvalidOperationException>(i.ReserveInitialStopRecovery);
    }
}
