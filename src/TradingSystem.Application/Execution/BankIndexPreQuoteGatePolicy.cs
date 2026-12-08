using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// A shared, pure slice of the production Bank Nifty entry path. Both the
// live-clock paper engine and historical adapter call this exact rule; the
// caller remains responsible for as-of inputs, OI, contract and quote gates.
public sealed record BankIndexPreQuoteGateDecision(
    bool Permitted, string RejectionOutcome, IReadOnlyList<string> Reasons,
    MarketLocationDecision Location,
    SessionMoveQualityDecision? Move,
    MatureEdgeEntryDecision? MatureEdge);

public static class BankIndexPreQuoteGatePolicy
{
    public static BankIndexPreQuoteGateDecision Evaluate(
        IReadOnlyList<StrategyPriceBar> completedSession,
        IReadOnlyList<StrategyPriceBar> previousSession,
        Direction direction, decimal atr,
        decimal openingRangeHigh, decimal openingRangeLow, int candleIntervalSeconds = 60,CompletedLevelRetest? completedRetest=null)
    {
        var context = SharedMarketContextPolicy.Analyze(completedSession, candleIntervalSeconds);
        var chop = MiddayChopConfirmationPolicy.EvaluateObservedPath(completedSession,
            direction, candleIntervalSeconds);
        if(!chop.Permitted && !chop.ConfirmationInvalidated &&
            CompletedLevelRetestPolicy.Confirms(completedRetest,completedSession,direction,atr))
            chop=new(true,true,["The specific completed breakout/retest supplies its own held-level confirmation; all location, maturity, OI and execution gates remain mandatory."]);
        if (!chop.Permitted && !chop.ConfirmationInvalidated &&
            context.Direction == direction &&
            EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(completedSession).Direction == direction)
            chop = new(true, true,
                ["The established direction has a completed held-base reclaim inside its pre-trigger budget; the specific one-minute resumption is ready without another five-minute wait."]);
        if (chop.Applies && chop.Permitted && chop.ConfirmationLevel is { } level &&
            chop.ConfirmedAtUtc is { } confirmedAt &&
            context.Direction == direction)
        {
            // Retaining a broader directional thesis does not preserve an entry
            // whose specific confirmation has failed in locally rotating trade.
            // New/unestablished trends retain their original acceptance path.
            var sign = direction == Direction.Buy ? 1m : -1m;
            if (completedSession.Where(b => b.OpenTimeUtc >= confirmedAt)
                .Any(b => sign * (b.Close - level) < 0m))
                chop = chop with { Permitted = false, Reasons =
                    ["The retained Bank directional thesis is locally rotating and its five-minute entry confirmation lost its level. Wait for fresh acceptance; the broader direction and existing positions are unchanged."] };
        }
        var location = MarketLocationPolicy.Evaluate(completedSession,
            previousSession, direction, atr, openingRangeHigh, openingRangeLow);
        if (completedSession.Count > 0)
        {
            var localTime = TimeOnly.FromDateTime(completedSession.Max(b => b.OpenTimeUtc)
                .AddSeconds(candleIntervalSeconds).ToOffset(TimeSpan.FromHours(5.5)).DateTime);
            var opening = MorningOpeningContextPolicy.Evaluate(localTime,
                completedSession, direction, candleIntervalSeconds);
            if (!opening.Permitted)
                return new(false, "MorningOpeningContextRejected", opening.Reasons, location, null, null);
        }
        if (!chop.Permitted)
            return new(false, "ChopConfirmationRejected", chop.Reasons, location, null, null);
        if (!location.Permitted)
            return new(false, "MarketLocationRejected", location.Reasons,
                location, null, null);

        // A NEW completed five-minute acceptance owns a new entry pattern.
        // Do not delay that reversal until a later reclaim, but never reuse an
        // older bucket merely because its broader directional thesis persists.
        var newlyConfirmed = chop.Applies && chop.Permitted && !chop.ConfirmationInvalidated &&
            chop.ConfirmationLevel is { } acceptedLevel && chop.ConfirmedAtUtc == context.AsOf &&
            completedSession.Count > 0 && (direction == Direction.Buy
                ? completedSession[^1].Close > acceptedLevel : completedSession[^1].Close < acceptedLevel);
        var move = SessionMoveQualityPolicy.Evaluate(completedSession, direction, atr,
            requireCausalPullback: context.Direction != direction && !newlyConfirmed);
        var mature = MatureEdgeEntryPolicy.Evaluate(move,
            MultiTimeframeDecisionPolicy.Analyze(completedSession, direction,
                openingRangeHigh, openingRangeLow), direction, completedSession, candleIntervalSeconds);
        return new(move.Permitted && mature.Permitted,
            move.Permitted && mature.Permitted ? "" : "SessionMoveQualityRejected",
            [.. move.Reasons, .. mature.Reasons], location, move, mature);
    }
}
