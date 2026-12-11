using System.Globalization;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Reconstruct opportunity state from closed candles: a stretched impulse in an
// unestablished market cannot become a fresh entry merely on the following bar.
public static class BankNiftyPullbackOpportunityPolicy
{
    public const string Version = "bank-pullback-opportunity-v4-independent-auction";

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
                if ((pullbackSeen && betterPrice && early.Direction == direction &&
                     EarlyContinuationEntryPolicy.Evaluate(prefix, anchorExtensionBeforeTrigger: true).Direction == direction) ||
                    NewLegAfterRejectedBalance(bars, direction, pending, i))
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
            $"The stretched {direction} retry at {bars[at].OpenTimeUtc.AddSeconds(intervalSeconds).ToUniversalTime():O} (close {bars[at].Close:F2}) is still unreset. Wait for a better-price resumption or a full five-minute hold outside the old range followed by a fresh pullback and reclaim.")]);
    }

    // A rejected price belongs to its old balance, not to every later move.
    // A full completed five-minute auction must accept prices outside the old
    // balance. A subsequent counter candle must hold outside it and a separate
    // directional close must reclaim that pullback before the old veto expires.
    public static bool NewLegAfterRejectedBalance(IReadOnlyList<StrategyPriceBar> bars, Direction side, int anchor, int end)
    {
        if (anchor < 4 || end >= bars.Count || end - anchor < 7 ||
            side is not (Direction.Buy or Direction.Sell)) return false;
        var sign = side == Direction.Buy ? 1m : -1m;
        decimal High(StrategyPriceBar b) => side == Direction.Buy ? b.High : -b.Low;
        decimal Low(StrategyPriceBar b) => side == Direction.Buy ? b.Low : -b.High;
        var boundary = High(bars[anchor]);
        for (var j = anchor - 4; j < anchor; j++) boundary = Math.Max(boundary, High(bars[j]));
        var trigger = bars[end];
        var pause = bars[end - 1];
        if (sign * (pause.Close - pause.Open) >= 0m || Low(pause) <= boundary ||
            sign * (trigger.Close - trigger.Open) <= 0m || sign * trigger.Close <= High(pause) ||
            Low(trigger) <= boundary) return false;
        // The completed exchange-aligned bar precedes the pause, not the trigger.
        var lastSlot = pause.OpenTimeUtc.Minute % 5;
        var last = end - 2 - lastSlot;
        if (last - 4 <= anchor || bars[last - 4].OpenTimeUtc.Minute % 5 != 0 ||
            trigger.OpenTimeUtc - bars[last - 4].OpenTimeUtc != TimeSpan.FromMinutes(end - last + 4)) return false;
        for (var j = last - 4; j < end - 1; j++)
            if (Low(bars[j]) <= boundary) return false;
        for (var j = anchor - 4; j <= end; j++)
        {
            var bar = bars[j];
            if (bar.Low <= 0m || bar.High < Math.Max(bar.Open, bar.Close) ||
                bar.Low > Math.Min(bar.Open, bar.Close) ||
                (j > anchor - 4 && bar.OpenTimeUtc - bars[j - 1].OpenTimeUtc != TimeSpan.FromMinutes(1)))
                return false;
        }
        var india = TimeSpan.FromHours(5.5);
        if (bars[anchor - 4].OpenTimeUtc.ToOffset(india).Date != trigger.OpenTimeUtc.ToOffset(india).Date)
            return false;
        return true;
    }
}
