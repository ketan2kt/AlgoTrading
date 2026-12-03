using System.Globalization;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Reconstruct opportunity state from closed candles: a stretched impulse in an
// unestablished market cannot become a fresh entry merely on the following bar.
public static class BankNiftyPullbackOpportunityPolicy
{
    public const string Version = "bank-pullback-opportunity-v3-reset-lifecycle";

    public static MarketContextAdmission Evaluate(IReadOnlyList<StrategyPriceBar> source,
        Direction direction, int intervalSeconds, DateTimeOffset? previousSameSideExit)
    {
        if (intervalSeconds != 60 || previousSameSideExit is null) return new(true, 0, []);
        var bars = SharedMarketContextPolicy.CompletedTail(source, intervalSeconds);
        var sign = direction == Direction.Buy ? 1m : -1m;
        int? stretched = null;
        var pullbackSeen = false;
        for (var i = 11; i < bars.Length; i++)
        {
            // The full compact base, not just its trigger, belongs to this retry.
            if (bars[i - 3].OpenTimeUtc <= previousSameSideExit) continue;
            var prefix = bars.Take(i + 1).ToArray();
            var early = EarlyContinuationEntryPolicy.Evaluate(prefix);
            if (stretched is { } pending && i > pending)
            {
                var betterPrice = sign * (bars[i].Close - bars[pending].Close) <= 0m;
                // The resumed entry must follow a separately completed pullback.
                // Once it does, the old opportunity is resolved, not a permanent
                // session price ceiling that could block a later genuine trend.
                if (pullbackSeen && betterPrice && early.Direction == direction &&
                    EarlyContinuationEntryPolicy.Evaluate(prefix, anchorExtensionBeforeTrigger: true).Direction == direction)
                    stretched = null;
                if (betterPrice && sign * (bars[i].Close - bars[i].Open) < 0m)
                    pullbackSeen = true;
            }
            // Only a trigger creating direction from an opposing-drifting base.
            if (sign * (bars[i - 1].Close - bars[i - 3].Close) > 0m) continue;
            if (early.Direction != direction ||
                EarlyContinuationEntryPolicy.Evaluate(prefix, anchorExtensionBeforeTrigger: true).Direction == direction)
                continue;
            if (SharedMarketContextPolicy.Analyze(prefix, intervalSeconds).Direction is null)
            {
                stretched = i;
                pullbackSeen = false;
            }
        }
        if (stretched is not { } at) return new(true, 0, []);
        return new(false, 0, [string.Create(CultureInfo.InvariantCulture,
            $"The stretched retry at {bars[at].OpenTimeUtc.AddSeconds(intervalSeconds).ToUniversalTime():O} (close {bars[at].Close:F2}) still owns this opportunity in unestablished structure. Wait for a completed pullback and resumption at a better price, not another candle farther into the move.")]);
    }
}
