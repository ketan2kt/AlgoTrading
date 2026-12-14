using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public enum EntryOpportunityPlaybook { Continuation, Reversal, RangeRejection, RangeEscape }
public sealed record EntryOpportunity(string Market, string Strategy, Direction Direction,
    EntryOpportunityPlaybook Playbook, DateTimeOffset PatternAtUtc, DateTimeOffset ExpiresAtUtc,
    decimal Trigger, decimal MinimumEntry, decimal MaximumEntry, decimal Invalidation,
    ProfessionalExitPlan Management, bool TargetExtension)
{
    public decimal? AcceptanceLevel { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? UnreclaimedRangeAtr { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PressureWindow? PressureTrigger { get; init; }
    public CompletedLevelRetest? RetestPattern { get; init; }
}
public sealed record EntryOpportunityReadiness(bool Permitted, string Stage, IReadOnlyList<string> Reasons);
public sealed record EntryOpportunityRoute<T>(T Candidate, Direction Direction, string Strategy,
    EntryOpportunityPlaybook Playbook, decimal Invalidation, ProfessionalExitPlan Management,
    bool TargetExtension)
{
    public decimal? AcceptanceLevel { get; init; }
    public decimal? MinimumEntry { get; init; }
    public decimal? MaximumEntry { get; init; }
    public CompletedLevelRetest? RetestPattern { get; init; }
}
public sealed record EntryOpportunityChoice<T>(T? Candidate, EntryOpportunity? Opportunity,
    IReadOnlyList<string> Reasons) where T : class;

// Candidate discovery is independent of admission. An unqualified preliminary
// route must not hide an already completed alternative pattern. Preserve a
// currently qualified primary; never keep an earlier approval after its inputs
// have changed, and never backdate qualification from a later finished chart.
public static class EntryOpportunityPolicy
{
    public const string Version = "entry-opportunity-v3-local-acceptance";

    public static EntryOpportunityChoice<T> Select<T>(string market, IReadOnlyList<StrategyPriceBar> bars,
        int intervalSeconds, IEnumerable<EntryOpportunityRoute<T>> routes,
        Func<T, EntryOpportunityReadiness> readiness) where T : class
    {
        ArgumentNullException.ThrowIfNull(bars); ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(readiness);
        if (market is not ("nifty" or "sensex" or "bank-nifty")) throw new ArgumentOutOfRangeException(nameof(market));
        if (intervalSeconds is not (60 or 300) || bars.Count < 2 ||
            bars.Zip(bars.Skip(1)).Any(p => p.First.OpenTimeUtc >= p.Second.OpenTimeUtc) ||
            bars.Any(b => b.Low <= 0m || b.High < Math.Max(b.Open,b.Close) || b.Low > Math.Min(b.Open,b.Close)))
            return new(null,null,["No valid completed opportunity inputs."]);
        var patternAt = bars[^1].OpenTimeUtc.AddSeconds(intervalSeconds);
        var atr = Atr(bars.TakeLast(15).ToArray());
        if (atr <= 0m) return new(null,null,["No positive opportunity price budget."]);
        var reasons = new List<string>();
        foreach (var route in routes)
        {
            var assessment=readiness(route.Candidate);
            if (!assessment.Permitted)
            {
                reasons.Add($"{route.Strategy}: {assessment.Stage}.");
                reasons.AddRange(assessment.Reasons);
                continue;
            }
            var price=bars[^1].Close;
            var sign=route.Direction==Direction.Buy?1m:-1m;
            if(route.Invalidation<=0m || sign*(price-route.Invalidation)<=0m)
            { reasons.Add($"{route.Strategy}: original pattern boundary is invalid.");continue; }
            var checkProgress = intervalSeconds == 60 && route.RetestPattern is null &&
                route.Playbook is EntryOpportunityPlaybook.Continuation or EntryOpportunityPlaybook.Reversal;
            // The exploration prefix changes neither the underlying setup nor its price history.
            if (intervalSeconds == 60 && route.RetestPattern is null &&
                (route.Playbook == EntryOpportunityPlaybook.Continuation ||
                    route.Strategy is "opening-range-breakout" or "exploration-opening-range-breakout") &&
                LocalProgressRejection(market, bars, route.Direction, route.Strategy) is { } rejection)
            {
                reasons.Add($"{route.Strategy}: {rejection}");
                continue;
            }
            if (checkProgress && market == "nifty" && UnconfirmedBreak(bars, sign, atr) is { } reason)
            {
                reasons.Add($"{route.Strategy}: {reason}");
                continue;
            }
            var opportunity=new EntryOpportunity(market,route.Strategy,route.Direction,route.Playbook,
                patternAt,patternAt.AddSeconds(2*intervalSeconds),price,
                route.MinimumEntry??(route.Direction==Direction.Buy?route.Invalidation:price-FirstEntryTimingPolicy.MaximumTriggerExtensionAtr*atr),
                route.MaximumEntry??(route.Direction==Direction.Sell?route.Invalidation:price+FirstEntryTimingPolicy.MaximumTriggerExtensionAtr*atr),
                route.Invalidation,route.Management,route.TargetExtension) {AcceptanceLevel=route.AcceptanceLevel,RetestPattern=route.RetestPattern,
                    UnreclaimedRangeAtr=checkProgress && market == "bank-nifty" ? BankRiskReference(bars, sign, atr) : null};
            if(!AllowsExecution(opportunity,patternAt,price,bars))
            { reasons.Add($"{route.Strategy}: price is outside the original accepted entry area.");continue; }
            return new(route.Candidate,opportunity,[..reasons,
                $"{Version}: {route.Playbook}; this completed pattern passed current admission at {patternAt:O}."]);
        }
        return new(null,null,reasons);
    }

    private static bool Contiguous(IReadOnlyList<StrategyPriceBar> bars, int count)
    {
        if (bars.Count < count) return false;
        for (var i = bars.Count - count + 1; i < bars.Count; i++)
            if (bars[i].OpenTimeUtc - bars[i - 1].OpenTimeUtc != TimeSpan.FromMinutes(1)) return false;
        return true;
    }

    private static decimal Extreme(IReadOnlyList<StrategyPriceBar> bars, decimal sign, int minutes) =>
        bars.Skip(bars.Count - minutes - 1).Take(minutes).Max(b => sign > 0 ? b.High : -b.Low);

    // A volume/EMA override or another index moving in the same direction
    // cannot establish progress on this index. Only use completed local bars.
    private static string? LocalProgressRejection(string market, IReadOnlyList<StrategyPriceBar> bars,
        Direction side, string strategy)
    {
        if ((market != "nifty" && (market != "sensex" || strategy != "Sensex controlled early pullback")) ||
            !Contiguous(bars, 16)) return null;
        var atr = Atr(bars.SkipLast(1).TakeLast(15).ToArray());
        if (atr <= 0m) return null;
        var sign = side == Direction.Buy ? 1m : -1m;
        var latest = bars[^1];
        decimal Progress(int minutes) => sign * (latest.Close - bars[^(minutes + 1)].Close);

        // A small trigger after a burst can satisfy the per-candle chase
        // limit. Distinguish deceleration from a fresh accelerating break.
        if (market == "nifty" && Progress(10) >= 3m * atr && Progress(5) >= 3m * atr &&
            sign * (bars[^2].Close - bars[^4].Close) >= 2m * atr &&
            Progress(1) < .5m * atr && sign * latest.Close > Extreme(bars, sign, 15))
            return "The break is stalling after a fast impulse; wait for fresh progress or a held retest.";

        if (market != "sensex" || Progress(5) > .5m * atr || sign * latest.Close > Extreme(bars, sign, 5))
            return null;

        // A single candle erasing a counter-move, or a bounce still inside
        // it, is not a resumption when the next local level is right ahead.
        var counterMove = sign * (bars[^3].Close - bars[^2].Close);
        var unrecovered = counterMove >= atr && Progress(1) < counterMove / 2m;
        var snapback = sign * (latest.Close - latest.Open) >= 1.5m * atr;
        return (unrecovered || snapback) &&
            SensexTimingResearch.OpposingLevel(bars, side) is { } level &&
            Math.Abs(level - latest.Close) < .5m * atr
            ? "The pullback has not cleared nearby opposing structure; wait for a break or a fresh resumption."
            : null;
    }

    private static string? UnconfirmedBreak(IReadOnlyList<StrategyPriceBar> bars, decimal sign, decimal atr)
    {
        if (!Contiguous(bars, 31)) return null;
        var close = sign * bars[^1].Close;
        var clearance = close - Extreme(bars, sign, 30);
        if (clearance <= 0m) return null;
        var impulse = close - sign * bars[^10].Open;
        // A fast retrace can look like trend acceleration. Require actual
        // clearance only when the preceding twenty minutes went against it.
        if (impulse >= 4m * atr && impulse > close - sign * bars[^30].Open && clearance < atr / 2m)
            return "The ten-minute surge reversed earlier drift but barely cleared the half-hour range; wait for clearance or a retest.";
        if (impulse >= atr || !Contiguous(bars, 61)) return null;
        var remaining = Extreme(bars, sign, 60) - close;
        return remaining >= 0m && remaining <= 2m * atr
            ? "The local break made little progress into an unbroken hourly level; wait for clearance or a retest."
            : null;
    }

    private static decimal? BankRiskReference(IReadOnlyList<StrategyPriceBar> bars, decimal sign, decimal atr)
    {
        var beforeShock = BankNiftyFailedAuctionPolicy.UnresolvedRangeAtr(bars);
        if (!LacksAcceptance(bars, sign, atr)) return beforeShock;
        return Math.Min(atr, beforeShock ?? atr);
    }

    private static bool LacksAcceptance(IReadOnlyList<StrategyPriceBar> bars, decimal sign, decimal atr)
    {
        if (!Contiguous(bars, 15)) return false;
        var last = bars[^1];
        var close = sign * last.Close;
        var clearance = close - Extreme(bars, sign, 10);
        if (close - sign * bars[^10].Open < 2m * atr)
            return close <= Extreme(bars, sign, 5) && clearance <= -atr / 2m;

        // A break on a long rejection wick is not acceptance: more was
        // surrendered than both the candle body and the break retained.
        var rejection = (sign > 0 ? last.High : -last.Low) - close;
        return clearance > 0m && rejection >= atr / 2m && rejection > clearance &&
            rejection > Math.Abs(last.Close - last.Open);
    }

    // Check the SAME attempt's frozen price area at execution. This does not
    // widen option stops, admit stale quotes or revive a different pattern.
    public static bool AllowsExecution(EntryOpportunity opportunity, DateTimeOffset atUtc, decimal underlying,
        IReadOnlyList<StrategyPriceBar> completedBars) =>
        atUtc>=opportunity.PatternAtUtc && atUtc<=opportunity.ExpiresAtUtc &&
        underlying>=opportunity.MinimumEntry && underlying<=opportunity.MaximumEntry &&
        (opportunity.Direction==Direction.Buy?underlying>opportunity.Invalidation:underlying<opportunity.Invalidation) &&
        (opportunity.AcceptanceLevel is not {} level ||
            (opportunity.Direction==Direction.Buy?underlying>level:underlying<level)) &&
        !completedBars.Where(b=>b.OpenTimeUtc>=opportunity.PatternAtUtc).Any(b=>
            opportunity.Direction==Direction.Buy?b.Close<=opportunity.Invalidation:b.Close>=opportunity.Invalidation);

    public static bool AllowsReplayExecution(EntryOpportunity? opportunity,HistoricalReplayFrame frame,string index,string? executionSymbol=null)
    {
        if(opportunity is null)return true; // Legacy approved modules retain their old contract.
        var revalidation=frame.ObservedEvaluation?.RevalidationFor(index);
        if(revalidation?.SourceChanged==true)return false;
        // Production records an empty refresh when the original candle is
        // still current. It then uses that attempt's original native close;
        // an empty refresh is not a missing entry input or a rejected pattern.
        var bars=revalidation?.Bars is {Count:>0} refreshed?refreshed.ToArray():frame.CompletedBars.Where(b=>b.Symbol==index && b.AvailableAtUtc<=frame.EvaluationAtUtc)
            .OrderBy(b=>b.OpenTimeUtc).Select(b=>new StrategyPriceBar(b.OpenTimeUtc,b.Open,b.High,b.Low,b.Close)).ToArray();
        if(bars.Length==0)return false;
        // Match the production final-candle check. A separately merged quote
        // feed is not the exact native candle source used by this entry gate.
        // Broker/quote freshness remains enforced by the existing admission.
        var at=executionSymbol is null?frame.AvailableAtUtc:
            frame.ObservedEvaluation?.ExecutionAt(index,executionSymbol,"Entry")??frame.AvailableAtUtc;
        return AllowsExecution(opportunity,at,bars[^1].Close,bars);
    }

    public static EntryOpportunityPlaybook Playbook(string strategy) =>
        strategy.Contains("range-edge",StringComparison.OrdinalIgnoreCase)?EntryOpportunityPlaybook.RangeRejection:
        strategy.Contains("range",StringComparison.OrdinalIgnoreCase)?EntryOpportunityPlaybook.RangeEscape:
        strategy.Contains("reversal",StringComparison.OrdinalIgnoreCase)?EntryOpportunityPlaybook.Reversal:
        EntryOpportunityPlaybook.Continuation;

    internal static decimal Atr(StrategyPriceBar[] bars)=>bars.Skip(1).Select((b,i)=>Math.Max(b.High-b.Low,
        Math.Max(Math.Abs(b.High-bars[i].Close),Math.Abs(b.Low-bars[i].Close)))).DefaultIfEmpty(0m).Average();
}
