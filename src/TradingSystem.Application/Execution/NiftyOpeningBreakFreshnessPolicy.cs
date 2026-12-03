using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public static class NiftyOpeningBreakFreshnessPolicy
{
    public const string Version = "nifty-opening-break-freshness-v1";

    public static MarketContextAdmission Evaluate(IReadOnlyList<StrategyPriceBar> bars,
        Direction direction, string strategy, int intervalSeconds = 60)
    {
        // An old opening-level crossing or single-candle micro-pullback is not
        // fresh acceptance in a rotating path. Preserve multi-pattern signals,
        // established pullback/retest strategies and efficient trend progress.
        if (strategy is not ("exploration-opening-range-breakout" or "early-pullback-resumption") || intervalSeconds != 60)
            return new(true, 0, []);
        var context = SharedMarketContextPolicy.Analyze(bars, intervalSeconds);
        if (context.Regime == SharedMarketRegime.WarmingUp || context.Efficiency >= .38m ||
            context.DirectionFlipRate <= .50m)
            return new(true, 0, []);
        var permitted = SharedMarketContextPolicy.AcceptedBreak(bars, direction) ||
            SharedMarketContextPolicy.HasCompletedBreakoutRetest(bars, direction, intervalSeconds);
        return new(permitted, 0, permitted
            ? ["The directional candidate has fresh local breakout/retest acceptance."]
            : ["The single-route directional candidate lacks fresh acceptance in a low-efficiency path where most direction changes reverse. Wait for fresh local breakout acceptance or a completed breakout/retest."]);
    }
}
