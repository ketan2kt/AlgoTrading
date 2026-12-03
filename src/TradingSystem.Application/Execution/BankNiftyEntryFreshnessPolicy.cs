using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public static class BankNiftyEntryFreshnessPolicy
{
    public const string Version = "bank-opposing-rotation-freshness-v2";
    public static MarketContextAdmission Evaluate(SharedMarketContext context,
        IReadOnlyList<StrategyPriceBar> bars, Direction direction, int interval)
    {
        if (context.Direction is not { } thesis || thesis == direction ||
            context.Efficiency >= .38m || context.DirectionFlipRate <= .50m)
            return new(true,0,[]);
        var confirmation = MiddayChopConfirmationPolicy.ConfirmCompletedStructure(bars,direction,interval);
        var fresh = confirmation.Permitted && confirmation.ConfirmedAtUtc is { } confirmedAt &&
            context.AsOf is { } asOf && asOf >= confirmedAt && asOf-confirmedAt <= TimeSpan.FromSeconds(interval);
        var resumption = MiddayChopConfirmationPolicy.ConfirmCompletedPullbackResumption(bars,direction,interval);
        var sign = direction == Direction.Buy ? 1m : -1m;
        var held = resumption.Permitted && resumption.ConfirmationLevel is { } level &&
            resumption.ConfirmedAtUtc is { } closedAt &&
            bars.Where(b=>b.OpenTimeUtc>=closedAt).All(b=>sign*(b.Close-level)>=0m);
        var permitted = fresh || held || SharedMarketContextPolicy.AcceptedBreak(bars,direction) ||
            SharedMarketContextPolicy.HasCompletedBreakoutRetest(bars,direction,interval);
        return new(permitted,0,permitted ? [] :
            ["An opposing impulse inside repeatedly rotating price action is not an accepted reversal. Wait for fresh local acceptance or a completed pullback/retest resumption."]);
    }
}
