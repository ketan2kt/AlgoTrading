using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Shared, side-effect-free ordering of the existing Sensex candidate paths.
// Keeping this priority in one place lets a historical clock reconstruct the
// same candidate before the later entry-quality and option-risk gates.
public sealed record SensexEntryCandidate(Direction? Direction,
    decimal Confidence, string Strategy, IReadOnlyList<string> Reasons);

public sealed record SensexEntrySelection(SensexEntryCandidate Candidate,
    bool Supplemental, bool PersistentDirectional,
    SensexEarlyPullbackDecision? EarlyCandidate,
    SensexPaperResearchEntryDecision? EarlyAssessment)
{
    public EntryOpportunity? Opportunity { get; init; }
    public bool Unclaimed { get; init; }
}

public static class SensexEntrySelectionPolicy
{
    public const string Version = "sensex-entry-selection-v8-repeated-peer-turn/" + EntryOpportunityPolicy.Version + "/" + EarlyContinuationEntryPolicy.Version + "/" + EarlyContinuationEntryPolicy.BodyReclaimVersion;
    public const decimal MaximumPersistentEntryExtensionAtr = 1.50m;

    // The selected route, not the preliminary momentum candidate, owns the
    // decision receipt. This is descriptive only and cannot admit a trade.
    public static DecisionFeatureSnapshotV2 DescribeSelection(DecisionFeatureSnapshotV2 snapshot,
        SensexEntrySelection selection, IReadOnlyList<StrategyPriceBar> bars)
    {
        var candidate = selection.Candidate;
        var atr = snapshot.Price * snapshot.AtrPercent / 100m;
        return snapshot with
        {
            Strategy = candidate.Strategy,
            CandidateDirection = candidate.Direction,
            CandidateConfidence = candidate.Confidence,
            SetupPhase = candidate.Direction is null ? "Scanning" :
                selection.Supplemental ? "SensexSetupCandidate" : "Candidate",
            ProposedStop = candidate.Direction is null ? null :
                candidate.Direction == Direction.Buy ? snapshot.Price - atr : snapshot.Price + atr,
            ProposedTarget = candidate.Direction is null ? null :
                candidate.Direction == Direction.Buy ? snapshot.Price + atr : snapshot.Price - atr,
            SupportingEvidence = [.. candidate.Reasons, .. MultiTimeframeDecisionPolicy.Analyze(
                bars, candidate.Direction, snapshot.OpeningRangeHigh, snapshot.OpeningRangeLow).Evidence]
        };
    }

    public static SensexEntrySelection Evaluate(
        SensexEntryCandidate primary,IReadOnlyList<StrategyPriceBar> bars,SensexSetupLifecycle lifecycle,
        PersistentDirectionalThesisV1? thesis,MarketStateAssessmentV2 marketState,
        decimal vwap,decimal fastEma,decimal slowEma,bool hasActivePosition,
        Func<SensexEntrySelection,EntryOpportunityReadiness>? readiness=null)
    {
        var existing=EvaluateExisting(primary,bars,lifecycle,thesis,marketState,vwap,fastEma,slowEma,hasActivePosition);
        if(hasActivePosition || bars.Count<2)return existing;
        var candidates=new List<SensexEntrySelection>();
        if(existing.Candidate.Direction is not null)candidates.Add(existing);
        // An explicitly spent persistent/participation pattern remains spent;
        // another route name must not revive its rejected extension on this bar.
        var terminal=existing.Candidate.Direction is null && (existing.Supplemental || existing.PersistentDirectional ||
            existing.Candidate.Strategy==DirectionalParticipationPolicy.SensexStrategy);
        if(!terminal)
        {
            var early=SensexEarlyPullbackResearchPolicy.Evaluate(bars);
            if(early.Direction is null)early=SensexPaperResearchEntryPolicy.DeriveLifecycleCandidate(lifecycle);
            var assessment=SensexPaperResearchEntryPolicy.Evaluate(early.Direction,early.Confidence,lifecycle,hasActivePosition,thesis);
            if(assessment.Permitted && early.Direction is {} side && existing.Candidate.Strategy!="Sensex controlled early pullback" &&
                SensexFailedBreakoutEntryPolicy.LocalRejection(bars,side) is null &&
                SensexFailedBreakoutEntryPolicy.Rejection(bars,side,marketState) is null)
                candidates.Add(new(new(side,assessment.EffectiveConfidence,"Sensex controlled early pullback",
                    [..early.Reasons,..assessment.Reasons]),true,false,early,assessment));
        }
        var interval=(int)(bars[^1].OpenTimeUtc-bars[^2].OpenTimeUtc).TotalSeconds;
        var choice=EntryOpportunityPolicy.Select("sensex",bars,interval,candidates.Select(c=>
            new EntryOpportunityRoute<SensexEntrySelection>(c,c.Candidate.Direction!.Value,c.Candidate.Strategy,
                EntryOpportunityPolicy.Playbook(c.Candidate.Strategy),
                c.Candidate.Direction==Direction.Buy?bars.TakeLast(5).Min(b=>b.Low):bars.TakeLast(5).Max(b=>b.High),
                MarketOptionPositionPolicy.ExitPlan("sensex",c.Candidate.Strategy),
                MarketOptionPositionPolicy.AllowsTargetExtension(c.Candidate.Strategy))),
            readiness??(_=>new(true,"PatternConfirmed",[])));
        return choice.Candidate is {} accepted?accepted with {Opportunity=choice.Opportunity,
            Candidate=ReferenceEquals(accepted.Candidate,existing.Candidate)?accepted.Candidate:
                accepted.Candidate with {Reasons=[..accepted.Candidate.Reasons,..choice.Reasons]}}:
            existing with {Unclaimed=!terminal && candidates.Count==0,
                Candidate=existing.Candidate with {Direction=null,Reasons=[..existing.Candidate.Reasons,..choice.Reasons]}};
    }

    public const string RepeatedTurn = "Sensex repeated peer turn";

    public static SensexEntrySelection OfferPressure(SensexEntrySelection existing,
        IReadOnlyList<StrategyPriceBar> bars, decimal vwap, MarketStateAssessmentV2 marketState,
        PressureWindow? frame, Func<SensexEntrySelection,EntryOpportunityReadiness> readiness)
    {
        if (!existing.Unclaimed || existing.Candidate.Direction != null || frame == null ||
            FuturesPressureEntryPolicy.Turn("sensex",bars,frame,vwap) is not { Direction: { } side } turn ||
            MiddayChopConfirmationPolicy.IsRangeLike(bars) ||
            PersistentDirectionalThesisAnalyzerV1.EntryExtensionAtr(bars) is not (<= MaximumPersistentEntryExtensionAtr) ||
            SensexFailedBreakoutEntryPolicy.LocalRejection(bars,side) != null ||
            SensexFailedBreakoutEntryPolicy.Rejection(bars,side,marketState) != null) return existing;
        var candidate = new SensexEntrySelection(new(side,turn.Confidence,"Sensex early pullback resumption",
            turn.Reasons),true,false,null,null);
        var strategy = candidate.Candidate.Strategy;
        var choice = EntryOpportunityPolicy.Select("sensex",bars,60,
            [new EntryOpportunityRoute<SensexEntrySelection>(candidate,side,strategy,EntryOpportunityPlaybook.Continuation,
                side == Direction.Buy ? bars.TakeLast(5).Min(b=>b.Low) : bars.TakeLast(5).Max(b=>b.High),
                MarketOptionPositionPolicy.ExitPlan("sensex",strategy),MarketOptionPositionPolicy.AllowsTargetExtension(strategy))],
            readiness);
        return choice.Opportunity is { } intent ? candidate with {
            Opportunity = FuturesPressureEntryPolicy.Bind(intent,frame,bars[^2]),
            Candidate = candidate.Candidate with { Reasons = [..turn.Reasons,..choice.Reasons] } } : existing;
    }

    public static SensexEntrySelection OfferRepeatedTurn(SensexEntrySelection existing,
        NiftyPeerTurnEntryPolicy.Turn turn, decimal participation, int filled, decimal confidence,
        IReadOnlyList<StrategyPriceBar> bars, Func<SensexEntrySelection,EntryOpportunityReadiness> readiness)
    {
        if (!existing.Unclaimed || existing.Candidate.Direction is not null || filled is < 0 or >= 3 ||
            (float)participation < .099802166f || bars.Count < 2 || bars[^1].Close!=turn.Price) return existing;
        var candidate=new SensexEntrySelection(new(turn.Direction,confidence,RepeatedTurn,
            [FormattableString.Invariant($"Three prior turns before pivot minute {turn.PivotMinute}; synchronized mean peer move {participation:P2}.")]),
            true,false,null,null);
        var choice=EntryOpportunityPolicy.Select("sensex",bars,60,
            [new EntryOpportunityRoute<SensexEntrySelection>(candidate,turn.Direction,RepeatedTurn,
                EntryOpportunityPlaybook.Reversal,turn.Pivot,MarketOptionPositionPolicy.ExitPlan("sensex",RepeatedTurn),
                MarketOptionPositionPolicy.AllowsTargetExtension(RepeatedTurn))],readiness);
        return choice.Opportunity is {} opportunity ? candidate with {Opportunity=opportunity} :
            existing with {Candidate=existing.Candidate with {Reasons=[..existing.Candidate.Reasons,..choice.Reasons]}};
    }

    private static SensexEntrySelection EvaluateExisting(
        SensexEntryCandidate primary,
        IReadOnlyList<StrategyPriceBar> bars,
        SensexSetupLifecycle lifecycle,
        PersistentDirectionalThesisV1? thesis,
        MarketStateAssessmentV2 marketState,
        decimal vwap, decimal fastEma, decimal slowEma,
        bool hasActivePosition)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(lifecycle);
        ArgumentNullException.ThrowIfNull(marketState);
        var candidate = primary;
        var supplemental = false;
        var persistent = false;
        SensexEarlyPullbackDecision? earlyCandidate = null;
        SensexPaperResearchEntryDecision? earlyAssessment = null;
        if (thesis is not null)
        {
            var thesisEntry = PersistentDirectionalPaperEntryPolicyV1.Evaluate(
                bars, thesis);
            if (!hasActivePosition && thesisEntry.Direction is not null &&
                (candidate.Direction is null ||
                 candidate.Direction == thesisEntry.Direction))
            {
                candidate = new(thesisEntry.Direction.Value,
                    thesisEntry.Confidence, "Sensex persistent directional thesis",
                    thesisEntry.Reasons);
                supplemental = true;
                persistent = true;
            }
        }
        if (candidate.Direction is null)
        {
            var early = SensexEarlyPullbackResearchPolicy.Evaluate(bars);
            if (early.Direction is null)
                early = SensexPaperResearchEntryPolicy.DeriveLifecycleCandidate(
                    lifecycle);
            earlyCandidate = early;
            var assessment = SensexPaperResearchEntryPolicy.Evaluate(
                early.Direction, early.Confidence, lifecycle,
                hasActivePosition, thesis);
            earlyAssessment = assessment;
            if (assessment.Permitted)
            {
                candidate = new(early.Direction!.Value,
                    assessment.EffectiveConfidence,
                    "Sensex controlled early pullback",
                    [.. early.Reasons, .. assessment.Reasons]);
                supplemental = true;
            }
            if (!supplemental && !hasActivePosition)
            {
                var range = RangePlaybookV2.Evaluate(bars, marketState);
                if (range.Direction is not null)
                {
                    candidate = new(range.Direction.Value, range.Confidence,
                        "Sensex range-edge rejection", range.Reasons);
                    supplemental = true;
                }
            }
            if (!supplemental && !hasActivePosition)
            {
                var directional = DirectionalParticipationPolicy.Evaluate(
                    bars, marketState, vwap, fastEma, slowEma);
                if (directional.Direction is not null)
                {
                    candidate = new(directional.Direction.Value,
                        directional.Confidence,
                        DirectionalParticipationPolicy.SensexStrategy,
                        directional.Reasons);
                    supplemental = true;
                }
            }
            if (!supplemental && !hasActivePosition)
            {
                var continuation = EarlyContinuationEntryPolicy.Evaluate(bars, vwap);
                if (continuation.Direction is null) continuation = EvaluateBodyReclaim(bars,vwap);
                if (continuation.Direction is not null)
                {
                    candidate = new(continuation.Direction.Value, continuation.Confidence,
                        "Sensex early pullback resumption", continuation.Reasons);
                    supplemental = true;
                }
            }
        }
        if (!supplemental)
        {
            var directional = DirectionalParticipationPolicy.Evaluate(bars,
                marketState, vwap, fastEma, slowEma);
            if (!hasActivePosition && directional.Direction is not null &&
                (candidate.Direction is null ||
                 candidate.Direction == directional.Direction))
            {
                candidate = new(directional.Direction.Value,
                    directional.Confidence,
                    DirectionalParticipationPolicy.SensexStrategy,
                    directional.Reasons);
                supplemental = true;
            }
        }
        if (candidate.Strategy == "Sensex controlled early pullback" &&
            candidate.Direction is { } controlledDirection &&
            SensexFailedBreakoutEntryPolicy.LocalRejection(bars, controlledDirection) is { } localRejection)
            candidate = candidate with { Direction = null, Reasons = [.. candidate.Reasons, localRejection] };
        if (candidate.Strategy == "Sensex controlled early pullback" &&
            candidate.Direction is { } earlyDirection &&
            SensexFailedBreakoutEntryPolicy.Rejection(bars, earlyDirection, marketState) is { } rejection)
            candidate = candidate with { Direction = null, Reasons = [.. candidate.Reasons, rejection] };
        if (candidate.Strategy == "Sensex range-edge rejection" && candidate.Direction is { } rangeDirection &&
            SensexFailedBreakoutEntryPolicy.OppositeRangeRejection(bars, rangeDirection, marketState) is { } rangeRejection)
            candidate = candidate with { Direction = null, Reasons = [.. candidate.Reasons, rangeRejection] };
        if (candidate.Strategy == DirectionalParticipationPolicy.SensexStrategy &&
            candidate.Direction is { } participationDirection)
        {
            if (SensexMaturePullbackConfirmationPolicy.ExtendedBaseRejection(
                    bars, participationDirection, fastEma) is { } baseRejection)
                candidate = candidate with { Direction = null, Reasons = [.. candidate.Reasons, baseRejection] };
            var confirmation = SensexMaturePullbackConfirmationPolicy.Evaluate(
                bars, participationDirection, marketState.MoveMaturityAtr);
            candidate = candidate with
            {
                Direction = confirmation.Permitted ? candidate.Direction : null,
                Reasons = [.. candidate.Reasons, .. confirmation.Reasons]
            };
            // Do not fall back to another candidate on this same candle after
            // rejecting its selected pullback. The reason reaches NoSignal audit.
        }
        // Retain the broader thesis through a strong move, but distinguish that
        // from a safe new entry. Do not fall back to a different path on the same
        // candle after rejecting the selected persistent entry for extension.
        // This applies only to Sensex; Nifty and existing positions are unchanged.
        if (persistent && candidate.Direction is not null)
        {
            var extension = PersistentDirectionalThesisAnalyzerV1.EntryExtensionAtr(bars);
            if (extension is null || extension > MaximumPersistentEntryExtensionAtr)
                candidate = candidate with { Direction = null, Reasons = [.. candidate.Reasons,
                    $"Sensex persistent entry is {extension:F2} ATR from EMA9 (limit {MaximumPersistentEntryExtensionAtr:F2}). Retain the thesis and wait for a fresh pullback confirmation within the entry budget."] };
        }
        return new(candidate, supplemental, persistent,
            earlyCandidate, earlyAssessment);
    }

    // Entering before the rejection wick clears is eligible only inside the
    // existing Sensex extension budget and outside the existing range-like
    // classification. A weaker body-only reclaim is not a chop escape.
    // This readiness belongs to the NEW earlier opportunity, not a veto of any
    // existing wick-confirmed entry, primary signal or already-open position.
    private static EarlyContinuationDecision EvaluateBodyReclaim(IReadOnlyList<StrategyPriceBar> bars, decimal vwap)
    {
        var early = EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars,vwap);
        if (early.Direction is not { } direction) return early;
        if (MiddayChopConfirmationPolicy.IsRangeLike(bars))
            return early with {Direction=null,Reasons=[..early.Reasons,
                "Sensex rotating structure requires the existing wick-confirmed entry; a body-only reclaim is not a range escape."]};
        var extension = PersistentDirectionalThesisAnalyzerV1.EntryExtensionAtr(bars);
        if (extension is null || extension>MaximumPersistentEntryExtensionAtr)
            return early with {Direction=null, Reasons=[..early.Reasons,
                "The earlier Sensex body reclaim exceeds the existing EMA9 extension budget; wait for the existing confirmed entry routes."]};
        return early;
    }
}
