using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class BankNiftyRetryAnchorTests
{
    // Recorded regular-session OHLC; no future bars or option marks in selection.
    private static readonly decimal[][] DecemberBase =
    [
        [62997.15m,63029.6m,62995.75m,63028.55m],
        [63035.2m,63046.1m,63032.15m,63046.1m],
        [63041.25m,63065.85m,63040.45m,63052.75m],
        [63056.8m,63056.8m,62996.15m,63014.9m],
        [63016m,63025.25m,63015.25m,63018.9m],
        [63015.65m,63026.05m,62993.25m,62995.2m],
        [62995.4m,62995.4m,62967.05m,62970.4m],
        [62974.75m,62983.25m,62973.6m,62975.6m],
        [62979.35m,62985.6m,62970.3m,62979.2m],
        [62979m,63007m,62975.2m,62985.75m],
        [62982.8m,62985.25m,62972.95m,62985.25m],
        [62989.2m,62989.2m,62935.25m,62935.25m]
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CounterDriftingFailedRetryCannotMoveItsOwnExtensionAnchor(bool mirror)
    {
        var start = new DateTimeOffset(2026,12,3,12,39,0,TimeSpan.FromHours(5.5));
        var bars = Bars(DecemberBase,start,mirror);
        var side = mirror ? Direction.Buy : Direction.Sell;
        var now = start.AddMinutes(12);
        var failure = start.AddMinutes(-1);
        Assert.Equal(side,EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.Evaluate(bars,anchorExtensionBeforeTrigger:true).Direction);
        // No cross-market or first-entry change: only the Bank retry route opts in.
        Assert.True(BankNiftyEntryStructurePolicy.Evaluate(bars,side,30m,60,now,
            entryRoute:EarlyContinuationEntryPolicy.Strategy).Permitted);
        Assert.True(BankNiftyEntryStructurePolicy.Evaluate(bars,side,30m,60,now,
            sameSideFailedExit:failure).Permitted);
        Assert.Equal(BankNiftyEntryStructurePolicy.ExtendedImpulse,
            BankNiftyEntryStructurePolicy.Evaluate(bars,side,30m,60,now,
                sameSideFailedExit:failure,entryRoute:EarlyContinuationEntryPolicy.Strategy).Rejection);
        // A future failure must never affect the current decision.
        Assert.True(BankNiftyEntryStructurePolicy.Evaluate(bars,side,30m,60,now,
            sameSideFailedExit:now.AddSeconds(1),entryRoute:EarlyContinuationEntryPolicy.Strategy).Permitted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlreadyProgressingBaseRetainsNovember25Winner(bool mirror)
    {
        decimal[][] prices =
        [
            [64070.6m,64095.35m,64070.05m,64082.9m],
            [64082.25m,64095.15m,64078.3m,64093.1m],
            [64094.25m,64129.7m,64094.25m,64104.55m],
            [64109.45m,64122.1m,64109.45m,64119.15m],
            [64120m,64120m,64078.45m,64078.45m],
            [64072.1m,64096.5m,64066.5m,64096.5m],
            [64092m,64104.55m,64092m,64098.5m],
            [64095.1m,64096.95m,64063.95m,64076.35m],
            [64079.95m,64082.25m,64070m,64070.05m],
            [64071.35m,64081.4m,64065.3m,64069.85m],
            [64068.6m,64086.85m,64064.95m,64068.8m],
            [64072.65m,64077.2m,64036.6m,64036.6m]
        ];
        var start = new DateTimeOffset(2026,11,25,11,44,0,TimeSpan.FromHours(5.5));
        var bars = Bars(prices,start,mirror);
        Assert.True(BankNiftyEntryStructurePolicy.Evaluate(bars,
            mirror ? Direction.Buy : Direction.Sell,30m,60,start.AddMinutes(12),
            sameSideFailedExit:start.AddMinutes(-1),entryRoute:EarlyContinuationEntryPolicy.Strategy).Permitted);
    }

    [Fact]
    public void SharedSelectorWaitsForCompletedContext()
    {
        var bars = Bars(DecemberBase,DateTimeOffset.UnixEpoch,false);
        for (var count = 0; count < 12; count++)
        {
            var candles = bars.Take(count).Select((b,i) => new Candle(
                new Guid(i,0,0,0,0,0,0,0,0,0,1),Guid.Empty,b.OpenTimeUtc,60,
                b.Open,b.High,b.Low,b.Close,0,"RecordedRegressionFixture")).ToArray();
            Assert.Null(BankNiftyEntrySelectionPolicy.Evaluate(candles).Direction);
        }
    }

    private static StrategyPriceBar[] Bars(decimal[][] rows,DateTimeOffset start,bool mirror) =>
        rows.Select((r,i) => new StrategyPriceBar(start.AddMinutes(i),
            mirror ? 140000-r[0] : r[0],mirror ? 140000-r[2] : r[1],
            mirror ? 140000-r[1] : r[2],mirror ? 140000-r[3] : r[3])).ToArray();
}
