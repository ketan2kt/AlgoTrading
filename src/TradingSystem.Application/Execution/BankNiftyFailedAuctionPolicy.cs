using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

/// <summary>
/// A new session extreme immediately rejected through the whole breakout candle
/// remains an auction to resolve, not permission to repeat a smaller local break.
/// Reconstruct from completed candles only; no order, exit or mutable state changes.
/// </summary>
public static class BankNiftyFailedAuctionPolicy
{
    public const string Version = "bank-failed-auction-v2-two-sided-recovery";

    // A violent break and immediate full reversal invalidate both sides of
    // the local range. Rebuild it from the tape, not from whether a trade
    // happened to fill. Freeze volatility before the shock inflates it.
    internal static decimal? UnresolvedRangeAtr(IReadOnlyList<StrategyPriceBar> bars)
    {
        const int rangeMinutes = 30;
        // Elapsed time alone is not acceptance. Only a confirmed escape or
        // the end of the contiguous session invalidates a failed break.
        var start = bars.Count - 1;
        while (start > 0 &&
               bars[start - 1].OpenTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).Date ==
               bars[^1].OpenTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).Date &&
               bars[start].OpenTimeUtc - bars[start - 1].OpenTimeUtc == TimeSpan.FromMinutes(1))
            start--;
        for (var i = bars.Count - 2; i >= start + rangeMinutes; i--)
        {
            var impulse = bars[i];
            var reversal = bars[i + 1];
            var up = impulse.Close > impulse.Open && reversal.Close < impulse.Low;
            var down = impulse.Close < impulse.Open && reversal.Close > impulse.High;
            if (!up && !down) continue;

            var prior = bars.Skip(i - rangeMinutes).Take(rangeMinutes).ToArray();
            var high = Extreme(prior, Direction.Buy);
            var low = Extreme(prior, Direction.Sell);
            if (up ? impulse.Close <= high : impulse.Close >= low) continue;
            var reference = EntryOpportunityPolicy.Atr(prior[^15..]);
            if (reference <= 0m || impulse.High - impulse.Low < 2m * reference ||
                reversal.High - reversal.Low < 2m * reference) continue;

            high = Math.Max(high, Math.Max(impulse.High, reversal.High));
            low = Math.Min(low, Math.Min(impulse.Low, reversal.Low));
            var cleared = false;
            for (var j = i + 3; j < bars.Count; j++)
            {
                if ((bars[j - 1].Close > high && bars[j].Close > high) ||
                    (bars[j - 1].Close < low && bars[j].Close < low))
                {
                    cleared = true;
                    break;
                }
            }
            if (!cleared) return reference;
        }
        return null;
    }

    public static string? Rejection(IReadOnlyList<StrategyPriceBar> source,
        Direction direction, int intervalSeconds = 60)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (direction is not (Direction.Buy or Direction.Sell))
            throw new ArgumentOutOfRangeException(nameof(direction));
        if (intervalSeconds is not (60 or 300)) return null;
        // A gap or a new session cannot supply an inferred failure/reclaim.
        // Existing data-readiness gates remain responsible for missing history.
        var bars = SharedMarketContextPolicy.CompletedTail(source, intervalSeconds);
        if (bars.Length < 14) return null;
        var sign = direction == Direction.Buy ? 1m : -1m;
        foreach (var failedSide in new[] { Direction.Buy, Direction.Sell })
        {
            var failedSign = failedSide == Direction.Buy ? 1m : -1m;
            var level = Extreme(bars.Take(12), failedSide);
            for (var i = 12; i < bars.Length - 1; i++)
            {
                var impulse = bars[i];
                var failure = bars[i + 1];
                var priorLevel = level;
                level = Extend(level, impulse, failedSide);
                var boundary = failedSide == Direction.Buy ? impulse.Low : impulse.High;
                var extreme = failedSide == Direction.Buy ? impulse.High : impulse.Low;
                // Require an actual close outside the prior session extreme and
                // a subsequent close through the opposite candle boundary.
                // Neither an extreme wick nor an ordinary pullback is a failure.
                if (failedSign * (impulse.Close - impulse.Open) <= 0m ||
                    failedSign * (impulse.Close - priorLevel) <= 0m ||
                    failedSign * (failure.Close - boundary) >= 0m) continue;
                if (bars.Skip(i + 1).Any(b => failedSign * (b.Close - extreme) > 0m)) continue;
                if (failedSide == direction)
                {
                    if (sign * (bars[^1].Close - boundary) <= 0m)
                        return "The session-extreme breakout was fully rejected; wait for a completed close reclaiming the failed candle's near boundary before retrying that direction.";
                    continue;
                }

                // Reuse two-close/three-bar acceptance, wholly after the failure.
                // Do not replace a deferred trade with an unconfirmed opposite
                // impulse, or reuse acceptance after a later close loses its level.
                decimal? acceptedLevel = null;
                if (i + 5 >= bars.Length)
                    return "The opposite-side entry has no accepted post-failure range break yet.";
                var reverseLevel = Extreme(bars.Skip(i + 1).Take(3), direction);
                for (var j = i + 5; j < bars.Length; j++)
                {
                    if (acceptedLevel is { } accepted && sign * (bars[j].Close - accepted) < 0m)
                        acceptedLevel = null;
                    if (sign * (bars[j - 1].Close - reverseLevel) > 0m &&
                        sign * (bars[j].Close - reverseLevel) > 0m)
                        acceptedLevel = reverseLevel;
                    reverseLevel = Extend(reverseLevel, bars[j - 1], direction);
                }
                if (acceptedLevel is null)
                    return "The opposite-side entry needs two completed closes beyond the post-failure range with that acceptance level still intact.";
            }
        }
        return null;
    }

    private static decimal Extreme(IEnumerable<StrategyPriceBar> bars, Direction side) =>
        side == Direction.Buy ? bars.Max(b => b.High) : bars.Min(b => b.Low);

    private static decimal Extend(decimal level, StrategyPriceBar bar, Direction side) =>
        side == Direction.Buy ? Math.Max(level, bar.High) : Math.Min(level, bar.Low);
}
