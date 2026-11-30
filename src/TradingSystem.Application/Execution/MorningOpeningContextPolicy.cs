using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record MorningOpeningContextDecision(bool Permitted, bool Applies,
    IReadOnlyList<string> Reasons);

// A local trend is not necessarily an accepted reversal of the opening auction.
// Reuse the existing break/resumption definitions; do not change stops or ban
// trading inside the opening range. Inputs are completed, as-of session bars.
public static class MorningOpeningContextPolicy
{
    public const string Version = "morning-opening-context-v1";
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);
    private static readonly MorningOpeningContextDecision Unaffected = new(true, false, []);

    public static MorningOpeningContextDecision Evaluate(TimeOnly localTime,
        IReadOnlyList<StrategyPriceBar> completedSession, Direction direction,
        int intervalSeconds = 60, string strategy = "")
    {
        ArgumentNullException.ThrowIfNull(completedSession);
        if (localTime < new TimeOnly(9, 30) || localTime >= new TimeOnly(11, 0) ||
            intervalSeconds != 60 || completedSession.Count < 15 ||
            SharedMarketContextPolicy.Family(strategy) == EntryStrategyFamily.RangeRejection)
            return Unaffected;

        var bars = completedSession.OrderBy(b => b.OpenTimeUtc).ToArray();
        var date = bars[^1].OpenTimeUtc.ToOffset(IndiaOffset).Date;
        var asOf = new DateTimeOffset(date.Add(localTime.ToTimeSpan()), IndiaOffset);
        var opening = new DateTimeOffset(date.AddHours(9).AddMinutes(15), IndiaOffset);
        // Never treat a truncated opening, a gap or an unfinished candle as
        // evidence of rotation. Existing freshness/availability gates still apply.
        if (bars[0].OpenTimeUtc != opening || bars[^1].OpenTimeUtc.AddMinutes(1) > asOf ||
            bars.Zip(bars.Skip(1)).Any(p =>
                p.Second.OpenTimeUtc - p.First.OpenTimeUtc != TimeSpan.FromMinutes(1)))
            return Unaffected;

        var high = bars.Take(15).Max(b => b.High);
        var low = bars.Take(15).Min(b => b.Low);
        var price = bars[^1].Close;
        var againstOpening = direction == Direction.Buy
            ? price < bars[0].Open : price > bars[0].Open;
        if (!againstOpening || price < low || price > high) return Unaffected;

        if (SharedMarketContextPolicy.AcceptedBreak(bars, direction) ||
            MiddayChopConfirmationPolicy.ConfirmCompletedStructure(bars, direction, intervalSeconds).Permitted)
            return new(true, true, ["Counter-opening direction has completed structure confirmation."]);

        return new(false, true, [FormattableString.Invariant(
            $"Morning rotation: price {price:F2} remains inside opening range {low:F2}–{high:F2} and the proposed direction opposes progress from open {bars[0].Open:F2}. Require an accepted local break or completed five-minute break/resumption.")]);
    }
}
