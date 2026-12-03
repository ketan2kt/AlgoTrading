using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class NiftyOpeningBreakFreshnessPolicyTests
{
    // Exact recorded Groww bars ending at 14:53 IST on 3 December.
    private static StrategyPriceBar[] Recorded()
    {
        decimal[,] rows = {
            {25609,25616.55m,25607.95m,25614.35m},{25616.95m,25619.05m,25614,25618.65m},
            {25619.7m,25619.7m,25605.95m,25606.1m},{25607.25m,25609.05m,25603.75m,25606.5m},
            {25606.55m,25609.35m,25601,25606.4m},{25609.1m,25616,25605.55m,25607.1m},
            {25610.25m,25613.05m,25607.1m,25611.5m},{25613.5m,25613.5m,25608.5m,25611.1m},
            {25611.15m,25611.15m,25604.7m,25605.55m},{25605.25m,25611.95m,25604.5m,25604.95m},
            {25606.15m,25610.2m,25602.85m,25609.1m},{25610.2m,25613,25610.2m,25610.5m},
            {25610.9m,25611.05m,25602.7m,25605.2m},{25605.1m,25605.6m,25589.1m,25589.1m},
            {25590.55m,25602.4m,25590.25m,25599.1m},{25601.75m,25601.75m,25587.95m,25587.95m},
            {25589.15m,25592.05m,25587.85m,25589.1m},{25590.4m,25590.4m,25578.65m,25578.65m},
            {25580.7m,25585.6m,25578.55m,25584.65m},{25585.9m,25585.9m,25573.4m,25573.4m},
            {25573.45m,25579.35m,25570.45m,25578.4m},{25579.55m,25579.55m,25567.8m,25567.8m}
        };
        var start = new DateTimeOffset(2026,12,3,14,32,0,TimeSpan.FromHours(5.5));
        return Enumerable.Range(0, rows.GetLength(0)).Select(i => new StrategyPriceBar(
            start.AddMinutes(i),rows[i,0],rows[i,1],rows[i,2],rows[i,3])).ToArray();
    }

    [Theory]
    [InlineData("exploration-opening-range-breakout")]
    [InlineData("early-pullback-resumption")]
    public void RecordedStaleOpeningBreakNeedsFreshAcceptanceInEitherDirection(string strategy)
    {
        var bars = Recorded();
        Assert.False(NiftyOpeningBreakFreshnessPolicy.Evaluate(bars, Direction.Sell,
            strategy).Permitted);
        var mirrored = bars.Select(b => new StrategyPriceBar(b.OpenTimeUtc,
            60000-b.Open,60000-b.Low,60000-b.High,60000-b.Close)).ToArray();
        Assert.False(NiftyOpeningBreakFreshnessPolicy.Evaluate(mirrored, Direction.Buy,
            strategy).Permitted);
    }

    [Fact]
    public void FreshLocalAcceptanceCanQualifyWithoutWaitingOutAClock()
    {
        var start = new DateTimeOffset(2026,12,3,14,0,0,TimeSpan.FromHours(5.5));
        var bars = Enumerable.Range(0,20).Select(i => new StrategyPriceBar(start.AddMinutes(i),
            i % 2 == 0 ? 104 : 100,105,99,i % 2 == 0 ? 100 : 104)).ToList();
        bars.Add(new(start.AddMinutes(20),100,100,97,98));
        bars.Add(new(start.AddMinutes(21),98,98,96,97));
        var context = SharedMarketContextPolicy.Analyze(bars);
        Assert.True(context.Efficiency < .38m && context.DirectionFlipRate > .50m);
        Assert.True(NiftyOpeningBreakFreshnessPolicy.Evaluate(bars, Direction.Sell,
            "exploration-opening-range-breakout").Permitted);
    }

    [Theory]
    [InlineData("opening-range-breakout")]
    [InlineData("ema-pullback-continuation")]
    [InlineData("exploration-intraday-range-breakout-retest")]
    public void OtherConfirmedPathsRemainUnchanged(string strategy) =>
        Assert.True(NiftyOpeningBreakFreshnessPolicy.Evaluate(Recorded(), Direction.Sell, strategy).Permitted);

    [Fact]
    public void EfficientTrendAndWarmupRemainForExistingGates()
    {
        var bars = Recorded().Select((b,i) => new StrategyPriceBar(b.OpenTimeUtc,
            100+i,102+i,99+i,101+i)).ToArray();
        Assert.True(NiftyOpeningBreakFreshnessPolicy.Evaluate(bars, Direction.Buy,
            "exploration-opening-range-breakout").Permitted);
        Assert.True(NiftyOpeningBreakFreshnessPolicy.Evaluate(bars.Take(10).ToArray(), Direction.Buy,
            "exploration-opening-range-breakout").Permitted);
    }
}
