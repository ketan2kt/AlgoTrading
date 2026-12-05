using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record MiddayChopConfirmationDecision(bool Applies, bool Permitted,
    IReadOnlyList<string> Reasons)
{
    public decimal? ConfirmationLevel { get; init; }
    public DateTimeOffset? ConfirmedAtUtc { get; init; }
    public bool ConfirmationInvalidated { get; init; }
}

/// <summary>
/// Requires completed-five-minute confirmation for chop. Legacy callers may
/// retain the midday-only window; regular index engines request all-session coverage.
/// </summary>
public static class MiddayChopConfirmationPolicy
{
    private static readonly TimeOnly WindowStart = new(11, 0);
    private static readonly TimeOnly WindowEnd = new(13, 30);

    public static MiddayChopConfirmationDecision Evaluate(TimeOnly indiaTime,
        IReadOnlyList<StrategyPriceBar> completedBars, Direction direction,
        MarketStructureQualitySnapshot structure, int sourceIntervalSeconds,
        bool includeOtherHours = false, bool relaxedNiftyEntries = false)
    {
        ArgumentNullException.ThrowIfNull(completedBars);
        ArgumentNullException.ThrowIfNull(structure);

        if (!includeOtherHours && (indiaTime < WindowStart || indiaTime > WindowEnd))
            return new(false, true, ["Outside the midday chop-confirmation window."]);

        var choppy = structure.State is MarketStructureQualityState.NoisyChop or
                         MarketStructureQualityState.StructuredRange ||
                     structure.State == MarketStructureQualityState.VolatilityTransition &&
                     structure.ChopScore >= .50m || includeOtherHours && IsRangeLike(completedBars);
        if (!choppy)
            return new(false, true, ["Midday structure is not classified as choppy; normal trend entries remain eligible."]);

        return Confirm(completedBars, direction, sourceIntervalSeconds, relaxedNiftyEntries);
    }

    public static MiddayChopConfirmationDecision EvaluateObservedPath(
        IReadOnlyList<StrategyPriceBar> completedBars, Direction direction, int sourceIntervalSeconds)
    {
        ArgumentNullException.ThrowIfNull(completedBars);
        return IsRangeLike(completedBars)
            ? Confirm(completedBars, direction, sourceIntervalSeconds)
            : new(false, true, ["The observed path is not range-like; normal trend entries remain eligible."]);
    }

    public static MiddayChopConfirmationDecision ConfirmCompletedStructure(
        IReadOnlyList<StrategyPriceBar> completedBars, Direction direction, int sourceIntervalSeconds) =>
        Confirm(completedBars, direction, sourceIntervalSeconds);

    internal static MiddayChopConfirmationDecision ConfirmCompletedPullbackResumption(
        IReadOnlyList<StrategyPriceBar> completedBars, Direction direction, int sourceIntervalSeconds) =>
        Confirm(completedBars, direction, sourceIntervalSeconds, requirePullbackResume: true);

    internal static MiddayChopConfirmationDecision ConfirmRangeEscape(
        IReadOnlyList<StrategyPriceBar> completedBars, Direction direction, int sourceIntervalSeconds) =>
        Confirm(completedBars, direction, sourceIntervalSeconds, requireRangeBreak: true);

    internal static bool IsRangeLike(IReadOnlyList<StrategyPriceBar> source)
    {
        if (source.Count < 12) return false;
        var bars = source.TakeLast(20).ToArray();
        var changes = bars.Zip(bars.Skip(1), (left, right) => right.Close - left.Close).ToArray();
        var travelled = changes.Sum(Math.Abs);
        var efficiency = travelled <= 0m ? 0m : Math.Abs(bars[^1].Close - bars[0].Close) / travelled;
        var signs = changes.Where(value => value != 0m).Select(Math.Sign).ToArray();
        var flipRatio = signs.Length < 2 ? 0m :
            (decimal)signs.Zip(signs.Skip(1)).Count(pair => pair.First != pair.Second) / (signs.Length - 1);
        // Reuse the existing structure analyser's range-like classification.
        return efficiency < .38m && flipRatio >= .40m;
    }

    private static MiddayChopConfirmationDecision Confirm(
        IReadOnlyList<StrategyPriceBar> completedBars, Direction direction, int sourceIntervalSeconds,
        bool relaxedNiftyEntries = false, bool requireRangeBreak = false, bool requirePullbackResume = false)
    {
        var fiveMinuteBars = AggregateFiveMinuteBars(completedBars, sourceIntervalSeconds);
        if (fiveMinuteBars.Length < 3)
            return new(true, false,
                ["Choppy structure is active; at least three completed five-minute bars are needed for a confirmation."]);
        if (fiveMinuteBars[^1].OpenTimeUtc.AddMinutes(5) <
            completedBars[^1].OpenTimeUtc.AddSeconds(sourceIntervalSeconds).AddMinutes(-5))
            return new(true, false, ["The completed five-minute confirmation is stale relative to the latest candle."]);

        var last = fiveMinuteBars[^1];
        var previous = fiveMinuteBars[^2];
        var prior = fiveMinuteBars[^3];
        if (last.OpenTimeUtc - previous.OpenTimeUtc != TimeSpan.FromMinutes(5) ||
            previous.OpenTimeUtc - prior.OpenTimeUtc != TimeSpan.FromMinutes(5))
            return new(true, false,
                ["Choppy structure is active; the latest three completed five-minute bars are not continuous, so confirmation is unavailable."]);
        var alignedClose = direction == Direction.Buy
            ? last.Close > last.Open && last.Close > previous.Close
            : last.Close < last.Open && last.Close < previous.Close;
        var breakLevel = direction == Direction.Buy
            ? relaxedNiftyEntries ? previous.High : Math.Max(previous.High, prior.High)
            : relaxedNiftyEntries ? previous.Low : Math.Min(previous.Low, prior.Low);
        var structureBreak = direction == Direction.Buy ? last.Close > breakLevel : last.Close < breakLevel;
        var pullbackResume = direction == Direction.Buy
            ? (previous.Close <= previous.Open || previous.Close < prior.Close) &&
              last.Close > previous.High && last.Close > last.Open
            : (previous.Close >= previous.Open || previous.Close > prior.Close) &&
              last.Close < previous.Low && last.Close < last.Open;

        var permitted = alignedClose && (requirePullbackResume ? pullbackResume :
            structureBreak || !requireRangeBreak && pullbackResume);
        if (permitted)
        {
            // Ordinary pullbacks through the breakout level are not the same
            // as rejecting the ENTIRE confirmation candle. Preserve the former.
            // Once the whole candle is rejected on a close, its old five-minute
            // permission requires two completed closes accepting it again.
            // This uses only subsequent completed bars, never a future bucket.
            var sign = direction == Direction.Buy ? 1m : -1m;
            var boundary = direction == Direction.Buy ? last.Low : last.High;
            var after = completedBars.Where(b => b.OpenTimeUtc >= last.OpenTimeUtc.AddMinutes(5)).ToArray();
            var rejectedAt = Array.FindLastIndex(after, b => sign * (b.Close - boundary) < 0m);
            if (rejectedAt >= 0 && (after.Length - rejectedAt - 1 < 2 ||
                !after.TakeLast(2).All(b => sign * (b.Close - boundary) >= 0m)))
                return new(true, false,
                    ["The entire five-minute confirmation candle was rejected on a later close. Wait for two completed closes accepting its boundary again, or a fresh five-minute confirmation; ordinary wick tests and pullbacks remain eligible."])
                    { ConfirmationInvalidated = true };
        }
        return permitted
            ? new(true, true,
                [relaxedNiftyEntries
                    ? "Trial completed five-minute direction-aligned close broke the previous bar or resumed a pullback."
                    : "A completed five-minute direction-aligned close confirmed a structure break or pullback resumption."])
                { ConfirmationLevel = structureBreak ? breakLevel : direction == Direction.Buy ? previous.High : previous.Low,
                    ConfirmedAtUtc = last.OpenTimeUtc.AddMinutes(5) }
            : new(true, false,
                ["Choppy structure is active; waiting for a completed five-minute direction-aligned structure break or pullback resumption."]);
    }

    internal static StrategyPriceBar[] AggregateFiveMinuteBars(
        IReadOnlyList<StrategyPriceBar> source, int sourceIntervalSeconds)
    {
        if (sourceIntervalSeconds == 300)
            return source.Where(value => value.OpenTimeUtc.ToUnixTimeSeconds() % 300 == 0)
                .ToArray();
        if (sourceIntervalSeconds <= 0 || sourceIntervalSeconds >= 300 ||
            300 % sourceIntervalSeconds != 0)
            return [];

        var expectedPerBar = 300 / sourceIntervalSeconds;
        return source.GroupBy(value => value.OpenTimeUtc.ToUnixTimeSeconds() / 300)
            .Where(group => group.Count() == expectedPerBar)
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var bars = group.OrderBy(value => value.OpenTimeUtc).ToArray();
                if (bars.Zip(bars.Skip(1), (left, right) =>
                        right.OpenTimeUtc - left.OpenTimeUtc)
                    .Any(gap => gap != TimeSpan.FromSeconds(sourceIntervalSeconds)))
                    return null;
                return new StrategyPriceBar(
                    DateTimeOffset.FromUnixTimeSeconds(group.Key * 300),
                    bars[0].Open, bars.Max(value => value.High), bars.Min(value => value.Low),
                    bars[^1].Close, bars.Sum(value => value.Volume));
            }).Where(value => value is not null).Cast<StrategyPriceBar>().ToArray();
    }
}
