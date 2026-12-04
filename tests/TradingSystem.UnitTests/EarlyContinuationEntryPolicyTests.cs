using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class EarlyContinuationEntryPolicyTests
{
    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void AcceptsFirstResumptionCloseAfterPullback(Direction direction)
    {
        var bars = Bars(direction);

        var decision = EarlyContinuationEntryPolicy.Evaluate(bars);

        Assert.Equal(direction, decision.Direction);
        Assert.True(direction == Direction.Buy ? decision.Stop < bars[^1].Close : decision.Stop > bars[^1].Close);
        Assert.Contains(decision.Reasons, reason => reason.Contains("first close"));
    }

    [Fact]
    public void DoesNotDeclareAnEntryBeforeMinimumCompletedContext()
    {
        var decision = EarlyContinuationEntryPolicy.Evaluate(Bars(Direction.Buy).Take(4).ToArray());

        Assert.Null(decision.Direction);
        Assert.Contains(decision.Reasons, reason => reason.Contains("5 completed bars"));
    }

    [Fact]
    public void RejectsResumptionAgainstVwapWithoutChangingAnyOtherRoute()
    {
        var bars = Bars(Direction.Buy);

        var decision = EarlyContinuationEntryPolicy.Evaluate(bars, bars[^1].Close + .01m);

        Assert.Null(decision.Direction);
        Assert.Contains(decision.Reasons, reason => reason.Contains("wrong side of VWAP"));
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void TriggerCannotReclassifyAnUninterruptedMoveAsAnEarlierPullback(Direction direction)
    {
        var bars = Enumerable.Range(0, 12).Select(index =>
        {
            var close = 100m + index * .8m;
            return new StrategyPriceBar(DateTimeOffset.UnixEpoch.AddMinutes(index),
                close - .2m, close + .1m, close - .3m, close);
        }).ToArray();
        if (direction == Direction.Sell)
            bars = bars.Select(bar => bar with { Open = 200m - bar.Open,
                High = 200m - bar.Low, Low = 200m - bar.High,
                Close = 200m - bar.Close }).ToArray();

        // Isolate the pullback classification from the extension anchor. The old
        // latest-EMA comparison called this all-directional sequence a pullback.
        var decision = EarlyContinuationEntryPolicy.Evaluate(bars,
            anchorExtensionBeforeTrigger: false);

        Assert.Null(decision.Direction);
        Assert.Contains(decision.Reasons, reason => reason.Contains("after a pullback"));
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void NiftyTriggerCannotMoveItsOwnExtensionReference(Direction direction)
    {
        decimal[] closes = [100m, 101m, 100.8m, 101m, 102m];
        var bars = closes.Select((close, index) =>
        {
            var open = index == 0 ? close : closes[index - 1];
            return new StrategyPriceBar(DateTimeOffset.UnixEpoch.AddMinutes(index),
                open, Math.Max(open, close) + .1m, Math.Min(open, close) - .1m, close);
        }).ToArray();
        if (direction == Direction.Sell)
            bars = bars.Select(bar => bar with { Open = 200m - bar.Open,
                High = 200m - bar.Low, Low = 200m - bar.High,
                Close = 200m - bar.Close }).ToArray();

        Assert.Equal(direction, EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateNifty(bars).Direction);
        Assert.Equal(direction, EarlyContinuationEntryPolicy.EvaluateNifty(Bars(direction)).Direction);
    }

    private static StrategyPriceBar[] Bars(Direction direction)
    {
        var closes = direction == Direction.Buy
            ? new[] { 100m, 100.6m, 101.2m, 101.8m, 102.4m, 102m, 102.2m, 102.9m }
            : new[] { 100m, 99.4m, 98.8m, 98.2m, 97.6m, 98m, 97.8m, 97.1m };
        return closes.Select((close, index) =>
        {
            var open = index == 0 ? close : closes[index - 1];
            return new StrategyPriceBar(DateTimeOffset.UnixEpoch.AddMinutes(index), open,
                Math.Max(open, close) + .2m, Math.Min(open, close) - .2m, close);
        }).ToArray();
    }
}
