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
