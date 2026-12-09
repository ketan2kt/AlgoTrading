using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class SensexBreakoutAtFillTests
{
    private static readonly DateTimeOffset Close = new(2026,12,9,7,56,0,TimeSpan.Zero);
    private const string Route = "Sensex early pullback resumption";

    [Theory]
    [InlineData(84462.87, 84464.93, 84451.42, 84450.69, true)] // 13:26, lost before entry
    [InlineData(84409.71, 84468.18, 84410.03, 84458.19, false)] // 14:31, holds
    [InlineData(84806.95, 84810.38, 84785.92, 84853.52, false)] // 09:41, extends
    [InlineData(83922.84, 83925, 83916.11, 83922.30, false)] // Nov25 winner: shallow retest
    public void FreshCashAtFillDistinguishesFailedFromHeldBreaks(double edge, double close, double low, double last, bool lost)
    {
        var bars = Enumerable.Range(0, 11).Select(i => new StrategyPriceBar(Close.AddMinutes(i-11),
            (decimal)edge-4, i == 10 ? (decimal)close+2 : (decimal)edge, i == 10 ? (decimal)low : (decimal)edge-10,
            i == 10 ? (decimal)close : (decimal)edge-3)).ToArray();
        var intent = SensexBreakoutAtFill.Freeze(Route, Direction.Buy, bars, 60)!;
        var now = Close.AddSeconds(39);
        var spot = new HistoricalReplayQuote("SENSEX", now.AddMilliseconds(-80), (decimal)last)
            {Source="UpstoxSnapshot",SourceAtUtc=now.AddMilliseconds(-100)};
        Assert.Equal(lost, intent.Lost(spot, now));
        Assert.False(intent.Lost(spot with {SourceAtUtc=now.AddSeconds(-6)}, now));
        Assert.False(intent.Lost(spot with {AvailableAtUtc=now.AddSeconds(1)}, now));
        Assert.False(intent.Lost(spot with {Source="CandleCloseProxy"}, now));
        Assert.False(intent.Lost(null, now));
        Assert.Null(SensexBreakoutAtFill.Freeze("Sensex controlled early pullback", Direction.Buy, bars, 60));
        Assert.Null(SensexBreakoutAtFill.Freeze(Route, Direction.Buy, bars[..4].Concat(bars[5..]).ToArray(), 60));
    }

    [Theory]
    [InlineData(84429.89, false)] // 10:47 PE: failed later, not at entry
    [InlineData(84462.95, false)] // touching the level is not a lost break
    [InlineData(84463.00, false)]
    [InlineData(84481.00, true)]
    public void PutRequiresConfirmedMoveBackAboveSupport(double price, bool lost)
    {
        var intent = new SensexBreakoutAtFill(Direction.Sell, 84462.95m, 84480m, Close);
        var at = Close.AddSeconds(1);
        Assert.Equal(lost,intent.Lost(new("SENSEX",at,(decimal)price)
            { Source="GrowwFeedSample",SourceAtUtc=at },at));
    }
}
