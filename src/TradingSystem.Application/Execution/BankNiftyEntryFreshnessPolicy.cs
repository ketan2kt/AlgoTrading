using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public static class BankNiftyEntryFreshnessPolicy
{
    public const string Version = "bank-opposing-rotation-freshness-v2";
    // A weak EMA turn cannot turn into an independent breakout just because
    // the rolling range lost a candle or the route changed. Keep its own
    // boundary for the five-bar breakout window, not for the whole session.
    internal static bool InUnresolvedBalance(StrategyPriceBar[] bars, SharedMarketContext context,
        IndexMomentumDecision candidate)
    {
        if (bars.Length < 16 || context.Direction != null || candidate.Direction is not { } side) return false;
        var sign = side == Direction.Buy ? 1m : -1m;
        decimal Edge(StrategyPriceBar b) => side == Direction.Buy ? b.High : -b.Low;
        var start = bars.Length - 1;
        while (start > 0 && bars.Length - start < 26 &&
               bars[start].OpenTimeUtc - bars[start - 1].OpenTimeUtc == TimeSpan.FromMinutes(1))
            start--;
        if (bars.Length - start < 16) return false;
        var latest = sign * bars[^1].Close;
        // Re-evaluate the current impulse before applying any earlier anchor.
        // A decisive local break is independent evidence, even inside a wider box.
        var currentAtr = EntryOpportunityPolicy.Atr(bars[^16..^1]);
        if (currentAtr <= 0m || latest > bars[^6..^1].Max(Edge) + currentAtr) return false;
        for (var i = bars.Length - 1; i >= Math.Max(start + 15, bars.Length - 6); i--)
        {
            var current = i == bars.Length - 1;
            if (current && candidate.EntryRoute != EarlyContinuationEntryPolicy.Strategy) continue;
            if (!current && sign * (bars[i + 1].Close - bars[i].Close) <= 0m) break;
            var prior = bars[Math.Max(i - 20, start)..i];
            var boundary = prior.Max(Edge);
            if (latest > boundary) continue;
            var at = context;
            if (!current)
            {
                var atr = EntryOpportunityPolicy.Atr(prior[^15..]);
                if (atr <= 0m || sign * bars[i].Close > prior.TakeLast(5).Max(Edge) + atr) continue;
                var prefix = bars[..(i + 1)];
                if (EarlyContinuationEntryPolicy.Evaluate(prefix).Direction != side) continue;
                at = SharedMarketContextPolicy.Analyze(prefix);
            }
            if (at.Regime == SharedMarketRegime.BalancedRange && at.Efficiency < .20m) return true;
        }
        return false;
    }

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
