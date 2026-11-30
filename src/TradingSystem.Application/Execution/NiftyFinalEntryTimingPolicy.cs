using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Revalidate the original admission, not a new strategy or a blanket signal-age limit.
public static class NiftyFinalEntryTimingPolicy
{
    public const string Version = "nifty-final-entry-timing-v1";

    public static bool RequiresRefresh(DateTimeOffset decisionAtUtc,
        DateTimeOffset submissionAtUtc, int intervalSeconds) =>
        intervalSeconds > 0 && submissionAtUtc >= decisionAtUtc.AddSeconds(intervalSeconds);

    public static FirstEntryTimingDecision Evaluate(DateTimeOffset decisionAtUtc,
        DateTimeOffset submissionAtUtc, int intervalSeconds,
        IReadOnlyList<StrategyPriceBar> bars, Direction direction)
    {
        if (intervalSeconds <= 0 || submissionAtUtc < decisionAtUtc)
            return new(false, 0m, 0m, ["Invalid final entry timing clock or candle interval."]);
        if (!RequiresRefresh(decisionAtUtc, submissionAtUtc, intervalSeconds))
            return new(true, 0m, 0m, ["Original entry timing is still on the same completed candle."]);

        var elapsedIntervals = (long)((submissionAtUtc - decisionAtUtc).Ticks /
            TimeSpan.FromSeconds(intervalSeconds).Ticks);
        var expectedOpen = decisionAtUtc.AddSeconds((elapsedIntervals - 1) * intervalSeconds);
        var completed = bars.Where(bar => bar.OpenTimeUtc.AddSeconds(intervalSeconds) <= submissionAtUtc)
            .OrderBy(bar => bar.OpenTimeUtc).TakeLast(30).ToArray();
        if (completed.Length == 0 || completed[^1].OpenTimeUtc != expectedOpen)
            return new(false, 0m, 0m, ["The latest completed candle is not available for final entry revalidation."]);

        return FirstEntryTimingPolicy.Evaluate(completed, direction);
    }
}
