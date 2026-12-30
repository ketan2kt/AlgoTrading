using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public static class NiftyEntryOpportunityPolicy
{
    // Only the distance used by the existing OI wall check. Never move a stop
    // or apply a rejected opening setup to an unrelated forecast or reversal.
    public static decimal InterestBarrierDistance(StrategyEvaluationContext context,
        StrategyEvaluationResult discovery, StrategySignal signal)
    {
        var distance = Math.Abs(signal.ProposedEntry - signal.ProposedStopLoss);
        var atr = context.CurrentPrice * context.AtrPercent / 100m;
        if (distance <= 0m) distance = atr;
        var bars = context.RecentCandles;
        if (signal.StrategyId != NiftyForecastPolicy.Interest || discovery.Signal is not null ||
            discovery.SpentOpeningBreak != signal.Direction || !context.RelaxedNiftyEntries ||
            context.CandleIntervalSeconds != 60 || bars.Count < 8 || atr <= 0m ||
            bars[^1].Close != context.CurrentPrice ||
            bars[^1].OpenTimeUtc.AddMinutes(1) != context.ObservedAtUtc) return distance;

        var buy = signal.Direction == Direction.Buy;
        var price = context.CurrentPrice;
        var opening = buy ? price - context.OpeningRangeLow : context.OpeningRangeHigh - price;
        var test = bars[^2];
        if (buy ? price > test.High : price < test.Low)
        {
            // A fresh impulse is independent unless it is still testing the
            // prior six-bar boundary. In that case respect the nearer anchor.
            var range = bars.TakeLast(8).Take(6);
            var edge = buy ? range.Max(b => b.High) : range.Min(b => b.Low);
            var tolerance = atr / 4m;
            if (buy ? test.Close < edge || test.Low > edge + tolerance
                    : test.Close > edge || test.High < edge - tolerance) return distance;
            var retest = (buy ? price - test.Low : test.High - price) + tolerance;
            return Math.Max(distance, Math.Min(opening, retest));
        }
        var trend = buy ? MarketStructureDirection.Bullish : MarketStructureDirection.Bearish;
        return context.MarketStructure.Direction == trend && NiftyEntryTrialProfile.TechnicalDirection(context, signal.Direction)
            ? Math.Max(distance, opening) : distance;
    }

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

    public static StrategySignal? QualifyIndependent(StrategyEvaluationContext context, StrategySignal signal,
        IReadOnlyList<StrategyPriceBar> session, IReadOnlyList<StrategyPriceBar> previous, DateTimeOffset now)
        => EvaluateIndependent(context, signal, session, previous, now).Signal;

    public static StrategyEvaluationResult EvaluateIndependent(StrategyEvaluationContext context, StrategySignal signal,
        IReadOnlyList<StrategyPriceBar> session, IReadOnlyList<StrategyPriceBar> previous, DateTimeOffset now)
    {
        StrategyEvaluationResult Reject(string reason) =>
            new(null, [$"{signal.StrategyId} {(signal.Direction == Direction.Buy ? "CE" : "PE")}: {reason}"]);
        if (!context.DataTradingPermitted) return Reject("DataTradingNotPermitted");
        if (!context.RegimeTradingPermitted) return Reject($"RegimeTradingNotPermitted: {context.Regime}");
        if (signal.MarketDataTimestampUtc != context.ObservedAtUtc)
            return Reject($"SignalCandleMismatch: {signal.MarketDataTimestampUtc:O} vs {context.ObservedAtUtc:O}");
        if (now < context.ObservedAtUtc) return Reject($"BeforeClose: {now:O} < {context.ObservedAtUtc:O}");
        if (session.Count == 0) return Reject("MissingSessionCandles");
        if (now >= signal.ExpiresAtUtc) return Reject($"SignalExpired: {now:O} >= {signal.ExpiresAtUtc:O}");
        var plan = NiftySignalRecoveryPolicy.ExitPlan(signal.Regime);
        var route = new EntryOpportunityRoute<StrategySignal>(signal, signal.Direction, signal.StrategyId,
            EntryOpportunityPolicy.Playbook(signal.StrategyId), signal.ProposedStopLoss, plan, plan.ExtendTarget)
        {
            AcceptanceLevel = signal.IndexConfirmationLevel,
            MinimumEntry = signal.Direction == Direction.Sell ? signal.RetestChaseBoundary : signal.IndexConfirmationLevel,
            MaximumEntry = signal.Direction == Direction.Buy ? signal.RetestChaseBoundary : signal.IndexConfirmationLevel,
            RetestPattern = RetestFor(signal,session,context.CurrentPrice*context.AtrPercent/100m)
        };
        var choice = EntryOpportunityPolicy.Select("nifty",session,context.CandleIntervalSeconds,[route],
            s => Assess(context,s,session,previous,now,false,true));
        if (choice.Opportunity is not { } intent) return Reject(string.Join(" ", choice.Reasons));
        return new(signal with
        {
            Opportunity = intent with { ExpiresAtUtc = IndexChartStrategies.Earlier(intent.ExpiresAtUtc,signal.ExpiresAtUtc) },
            SupportingReasons = [..signal.SupportingReasons, ..choice.Reasons]
        }, []);
    }

    private static EntryOpportunityReadiness Assess(StrategyEvaluationContext context,StrategySignal signal,
        IReadOnlyList<StrategyPriceBar> session,IReadOnlyList<StrategyPriceBar> previous,DateTimeOffset? evaluatedAtUtc,
        bool newlyDiscovered, bool useSignalRisk=false)
    {
        var timing=FirstEntryTimingPolicy.Evaluate(context.RecentCandles,signal.Direction);
        if(!timing.Permitted)return new(false,"FirstEntryTimingRejected",timing.Reasons);
        if(!NiftyBreakoutRetestStrategy.AllowsCurrentPrice(signal,context.CurrentPrice))
            return new(false,"RetestPriceRejected",["The accepted retest does not hold."]);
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
