using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using Pair = TradingSystem.Infrastructure.MarketData.GrowwSensexFuturesMarketDataService.CloseContracts;

namespace TradingSystem.ContractTests;

public sealed class CloseContractsTests
{
    [Theory]
    [InlineData(0, 8000)]
    [InlineData(52000, 8000)]
    [InlineData(53800, 6200)]
    [InlineData(59100, 900)]
    [InlineData(59999, 1)]
    public void RestartCannotReserveNextMinuteForOldHistory(int elapsed, int expected)
    {
        var minute = new DateTimeOffset(2026, 12, 30, 6, 0, 0, TimeSpan.Zero);
        var now = minute.AddMilliseconds(elapsed);
        Assert.Equal(TimeSpan.FromMilliseconds(expected),
            GrowwSensexFuturesMarketDataService.HistoryBudget(now, true, false));
        Assert.Equal(TimeSpan.FromSeconds(8), GrowwSensexFuturesMarketDataService.HistoryBudget(now, true, true));
        Assert.Equal(TimeSpan.FromSeconds(8), GrowwSensexFuturesMarketDataService.HistoryBudget(now, false, false));
        Assert.Equal(minute.AddSeconds(52), GrowwSensexFuturesMarketDataService.PreparationAt(minute.AddMinutes(1), true));
        Assert.Equal(minute.AddSeconds(59), GrowwSensexFuturesMarketDataService.PreparationAt(minute.AddMinutes(1), false));
    }

    [Theory]
    [InlineData("sensex")]
    [InlineData("nifty")]
    public void PrefetchDoesNotHoldOrCrossMinutesAndMarkets(string code)
    {
        var market = TradingMarketCatalog.Get(code);
        var other = code == "sensex" ? TradingMarketCatalog.Nifty : TradingMarketCatalog.Sensex;
        var close = new DateTimeOffset(2026,12,30,6,0,0,TimeSpan.Zero);
        var cash = new Instrument(Guid.NewGuid(), market.Exchange, market.UnderlyingSymbol,
            InstrumentSegment.Cash, InstrumentType.Index, close);
        cash.UpdateBrokerMetadata("1",market.Exchange + "-" + market.UnderlyingSymbol,null,null,1,5);
        var future = new Instrument(Guid.NewGuid(), market.Exchange, market.ExecutionUnderlying + "26DECFUT",
            InstrumentSegment.FuturesAndOptions,InstrumentType.Future,close);
        future.UpdateBrokerMetadata("2", market.Exchange + "-" + future.TradingSymbol,new(2026,12,31),null,20,5);
        var pair = new Pair(close,cash,future);
        var pending = new TaskCompletionSource<Pair?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Null(Pair.Ready(pending.Task,market,close));
        Assert.Null(Pair.Ready(Task.FromCanceled<Pair?>(new CancellationToken(true)),market,close));
        var failed = Task.FromException<Pair?>(new TimeoutException());
        Assert.Null(Pair.Ready(failed,market,close));
        _ = failed.Exception;
        pending.SetResult(pair);
        Assert.Same(pair,Pair.Ready(pending.Task,market,close.AddMilliseconds(100)));
        Assert.Null(Pair.Ready(pending.Task,other,close));
        Assert.Null(Pair.Ready(pending.Task,market,close.AddMilliseconds(-1)));
        Assert.Null(Pair.Ready(pending.Task,market,close.AddSeconds(1)));
        var later = close.AddDays(2);
        Assert.Null(Pair.Ready(Task.FromResult<Pair?>(pair with { Close = later }),market,later));
    }
}
