using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public static class NiftyEntryOpportunityPolicy
{
    public static StrategyEvaluationResult OfferMomentum(StrategyEvaluationContext context, StrategySignal signal,
        IReadOnlyList<StrategyPriceBar> session, IReadOnlyList<StrategyPriceBar> previous, DateTimeOffset now)
    {
        if (!NiftyMomentumPolicy.Owns(signal.StrategyId) || now < signal.MarketDataTimestampUtc ||
            now >= signal.ExpiresAtUtc) return new(null, ["Invalid or expired momentum decision."]);
        var plan = NiftySignalRecoveryPolicy.ExitPlan(signal.Regime);
        var result = EntryOpportunityPolicy.Select("nifty", session, 60,
            [new EntryOpportunityRoute<StrategySignal>(signal, signal.Direction, signal.StrategyId,
                EntryOpportunityPlaybook.Continuation, signal.ProposedStopLoss, plan, plan.ExtendTarget)],
            s => Assess(context, s, session, previous, now, newlyDiscovered: false, useSignalRisk: true));
        return result.Opportunity is { } intent && result.Candidate is not null
            ? new(signal with { Opportunity = intent with
                { ExpiresAtUtc = intent.ExpiresAtUtc < signal.ExpiresAtUtc ? intent.ExpiresAtUtc : signal.ExpiresAtUtc },
                SupportingReasons = [..signal.SupportingReasons, ..result.Reasons] }, [])
            : new(null, result.Reasons);
    }

    public static StrategyEvaluationResult Evaluate(StrategyEvaluationContext context,StrategyEvaluationResult existing,
        IReadOnlyList<StrategyPriceBar> session,IReadOnlyList<StrategyPriceBar> previous,DateTimeOffset? evaluatedAtUtc=null,
        IReadOnlyList<StrategySignal>? confirmedAlternatives=null)
    {
        var primary=existing.Signal;
        var early=EarlyContinuationEntryPolicy.EvaluateNifty(context.RecentCandles,context.Vwap);
        StrategySignal? alternative=early.Direction is not null?EarlyContinuationEntryPolicy.ToSignal(context,early):null;
        if(alternative is not null && (primary is null || primary.Direction==alternative.Direction &&
            !FirstEntryTimingPolicy.Evaluate(context.RecentCandles,primary.Direction).Permitted))primary=alternative;
        var signals=new List<StrategySignal>();
        if(primary is not null)signals.Add(primary);
        foreach(var confirmed in confirmedAlternatives??[])
            if(!signals.Any(s=>s.StrategyId==confirmed.StrategyId))signals.Add(confirmed);
        if(alternative is not null && alternative.StrategyId!=primary?.StrategyId)signals.Add(alternative);
        var selected=EntryOpportunityPolicy.Select("nifty",session,context.CandleIntervalSeconds,
            signals.Select(s=>new EntryOpportunityRoute<StrategySignal>(s,s.Direction,s.StrategyId,
                EntryOpportunityPolicy.Playbook(s.StrategyId),s.ProposedStopLoss,
                NiftySignalRecoveryPolicy.ExitPlan(s.Regime),NiftySignalRecoveryPolicy.ExitPlan(s.Regime).ExtendTarget)
                {AcceptanceLevel=s.IndexConfirmationLevel,RetestPattern=RetestFor(s,session,context.CurrentPrice*context.AtrPercent/100m),
                 MinimumEntry=s.Direction==Direction.Sell?s.RetestChaseBoundary:s.IndexConfirmationLevel,
                 MaximumEntry=s.Direction==Direction.Buy?s.RetestChaseBoundary:s.IndexConfirmationLevel}),
            signal=>Assess(context,signal,session,previous,evaluatedAtUtc,
                ReferenceEquals(signal,alternative) && !ReferenceEquals(primary,alternative)));
        return selected.Candidate is {} accepted?new(accepted with {Opportunity=selected.Opportunity! with
            {ExpiresAtUtc=accepted.ExpiresAtUtc<selected.Opportunity!.ExpiresAtUtc?accepted.ExpiresAtUtc:selected.Opportunity.ExpiresAtUtc},
            SupportingReasons=[..accepted.SupportingReasons,..selected.Reasons]},[]):
            new(null,[..existing.FailedConditions,..selected.Reasons]);
    }

    public static StrategyEvaluationResult OfferFailedRebound(StrategyEvaluationResult existing, StrategyEvaluationContext context,
        IReadOnlyList<StrategyPriceBar> session, IReadOnlyList<StrategyPriceBar> previous, DateTimeOffset now)
    {
        if (existing.Signal is not null || NiftyFailedReboundPolicy.Find(context, session) is not { } signal ||
            now < session[^1].OpenTimeUtc.AddMinutes(1) || now >= signal.ExpiresAtUtc)
            return existing;

        var plan = NiftySignalRecoveryPolicy.ExitPlan(signal.Regime);
        var choice = EntryOpportunityPolicy.Select("nifty", session, 60,
            [new EntryOpportunityRoute<StrategySignal>(signal, Direction.Sell, signal.StrategyId,
                EntryOpportunityPlaybook.Reversal, signal.ProposedStopLoss, plan, plan.ExtendTarget)],
            s => Assess(context, s, session, previous, now, newlyDiscovered: false, useSignalRisk: true));
        return choice.Opportunity is { } intent
            ? new(signal with { Opportunity = intent with { ExpiresAtUtc = signal.ExpiresAtUtc },
                SupportingReasons = [..signal.SupportingReasons, ..choice.Reasons] }, [])
            : new(null, [..existing.FailedConditions, ..choice.Reasons]);
    }

    public static StrategyEvaluationResult OfferPressure(StrategyEvaluationResult existing, StrategyEvaluationContext context,
        IReadOnlyList<StrategyPriceBar> session, IReadOnlyList<StrategyPriceBar> previous, DateTimeOffset now,
        PressureWindow? frame)
    {
        if (existing.Signal != null || frame == null || context.CandleIntervalSeconds != 60 ||
            !context.DataTradingPermitted || !context.RegimeTradingPermitted ||
            FuturesPressureEntryPolicy.Turn("nifty",session,frame,context.Vwap) is not { Direction: { } side } turn ||
            context.CurrentPrice != session[^1].Close || context.RegimeBias is { } bias && bias != side ||
            EarlyContinuationEntryPolicy.EvaluateNifty(context.RecentCandles,context.Vwap).Direction != null)
            return existing;
        var signal = EarlyContinuationEntryPolicy.ToSignal(context,turn);
        var plan = NiftySignalRecoveryPolicy.ExitPlan(signal.Regime);
        var choice = EntryOpportunityPolicy.Select("nifty",session,60,
            [new EntryOpportunityRoute<StrategySignal>(signal,side,signal.StrategyId,EntryOpportunityPlaybook.Continuation,
                signal.ProposedStopLoss,plan,plan.ExtendTarget)], s => Assess(context,s,session,previous,now,
                    newlyDiscovered:false, useSignalRisk:true));
        if (choice.Opportunity is not { } intent)
            return existing with { FailedConditions = [..existing.FailedConditions,..choice.Reasons] };
        var bound = FuturesPressureEntryPolicy.Bind(intent,frame,session[^2]);
        if (now > bound.ExpiresAtUtc) return existing;
        return new(signal with { Opportunity = bound, SupportingReasons = [..signal.SupportingReasons,..choice.Reasons] },[]);
    }

    private static EntryOpportunityReadiness Assess(StrategyEvaluationContext context,StrategySignal signal,
        IReadOnlyList<StrategyPriceBar> session,IReadOnlyList<StrategyPriceBar> previous,DateTimeOffset? evaluatedAtUtc,
        bool newlyDiscovered, bool useSignalRisk=false)
    {
        var timing=FirstEntryTimingPolicy.Evaluate(context.RecentCandles,signal.Direction);
        if(!timing.Permitted)return new(false,"FirstEntryTimingRejected",timing.Reasons);
        if(!NiftyBreakoutRetestStrategy.AllowsCurrentPrice(signal,context.CurrentPrice))
            return new(false,"RetestPriceRejected",["The accepted retest does not hold."]);
        // Pressure is a primary opportunity only when normal discovery was silent.
        // Price it with the exact risk-aware structure and quality policy used at final admission.
        var structure=useSignalRisk ? NiftySignalFeaturePolicy.EntryStructure(context,signal) :
            NiftySignalFeaturePolicy.EntryStructure(context);
        var gate=NiftyPreQuoteEntryGatePolicy.Evaluate(TimeOnly.FromDateTime((evaluatedAtUtc??session[^1].OpenTimeUtc
                .AddSeconds(context.CandleIntervalSeconds)).ToOffset(TimeSpan.FromHours(5.5)).DateTime),
            session,previous,signal.Direction,structure,MultiTimeframeDecisionPolicy.Analyze(session,signal.Direction,
                context.OpeningRangeHigh,context.OpeningRangeLow),context.CandleIntervalSeconds,
            context.CurrentPrice*context.AtrPercent/100m,context.OpeningRangeHigh,context.OpeningRangeLow,
            relaxedNiftyEntries:true,applyNiftyMorningQuality:true,strategy:signal.StrategyId,
            completedRetest:RetestFor(signal,session,context.CurrentPrice*context.AtrPercent/100m));
        if(!gate.Permitted)return new(false,gate.RejectionOutcome,gate.Reasons);
        var strong=context.RegimeBias==signal.Direction && context.Regime is MarketRegime.GapDownContinuation or
            MarketRegime.GapUpContinuation or MarketRegime.StrongBearishTrend or MarketRegime.StrongBullishTrend;
        if(newlyDiscovered)
        {
            var own=MarketStructureQualityAnalyzer.Analyze(session,signal.Direction,context.CurrentPrice,context.Vwap,
                context.AtrPercent,context.OpeningRangeHigh,context.OpeningRangeLow,Math.Abs(signal.ProposedEntry-signal.ProposedStopLoss));
            var admission=PaperEntryQualityPolicy.Evaluate(own,signal.Direction,signal.StrategyId,strong,
                context.RegimeConfidence,context.RelativeVolume,completedBars:session);
            if(!admission.Permitted)return new(false,"DevelopingPatternQualityRejected",admission.Reasons);
        }
        var quality=PaperEntryQualityPolicy.Evaluate(structure,signal.Direction,signal.StrategyId,strong,
            context.RegimeConfidence,context.RelativeVolume,relaxedNiftyEntries:true,completedBars:session);
        var chain=EntryChainConsistencyPolicy.Evaluate(ProfessionalTradeFramework.Map(
            MarketStateRouterV2.Analyze(context.RecentCandles,context.Vwap,context.FastEma,context.SlowEma)),quality);
        return new(chain.Permitted,chain.Permitted?"Ready":"EntryChainRejected",chain.Reasons);
    }

    private static CompletedLevelRetest? RetestFor(StrategySignal signal,IReadOnlyList<StrategyPriceBar> bars,decimal atr)=>
        signal.StrategyId==NiftyBreakoutRetestStrategy.Id?CompletedLevelRetestPolicy.Find(bars,signal.Direction,atr)
            .FirstOrDefault(p=>p.Pivot==signal.IndexConfirmationLevel && p.ChaseBoundary==signal.RetestChaseBoundary):null;
}
