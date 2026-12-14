using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Keep Bank's primary and supplemental entry routes identical in production and
// replay. The position strategy remains stable for protection/cooldown ownership.
public static class BankNiftyEntrySelectionPolicy
{
    public const string RepeatedPeerTurn = "bank-repeated-peer-turn";
    public const string Version = "bank-entry-selection-v6-balanced-pullback/" + EntryOpportunityPolicy.Version + "/" + EarlyContinuationEntryPolicy.Version + "/" + EarlyContinuationEntryPolicy.BodyReclaimVersion + "/" + EarlyContinuationEntryPolicy.HeldBaseVersion;
    public static IndexMomentumDecision Evaluate(IReadOnlyList<Candle> candles,
        Func<IndexMomentumDecision,EntryOpportunityReadiness>? readiness=null)
        => Evaluate(candles,out _,readiness);

    public static IndexMomentumDecision Evaluate(IReadOnlyList<Candle> candles, out bool unclaimed,
        Func<IndexMomentumDecision,EntryOpportunityReadiness>? readiness=null)
    {
        unclaimed=false;
        var primary = IndexMomentumBreakoutPolicy.EvaluateBankNifty(candles,out var momentumClaimed);
        if (candles.Count < 12) return primary;
        var bars = candles.Select(c => new StrategyPriceBar(c.OpenTimeUtc,
            c.Open, c.High, c.Low, c.Close)).ToArray();
        var interval = candles[^1].IntervalSeconds;
        var context = SharedMarketContextPolicy.Analyze(bars, interval);
        var early = EarlyContinuationEntryPolicy.Evaluate(bars);
        if (early.Direction is null) early = EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars);
        // When local EMA discovery is still silent, an established thesis plus
        // a held base and a NEW completed five-minute confirmation independently
        // establishes resumption. Do not borrow an older bucket's permission
        // to manufacture an additional intrabucket/reversal discovery route.
        if (early.Direction is null && context.Direction is { } thesis &&
            MiddayChopConfirmationPolicy.IsRangeLike(bars))
        {
            var held = EarlyContinuationEntryPolicy.EvaluateHeldBaseReclaim(bars);
            var confirmation = MiddayChopConfirmationPolicy.ConfirmCompletedStructure(bars, thesis, interval);
            if (held.Direction == thesis && confirmation.Permitted &&
                confirmation.ConfirmedAtUtc == context.AsOf) early = held;
        }
        var candidates=new List<IndexMomentumDecision>();
        var retests=new Dictionary<IndexMomentumDecision,CompletedLevelRetest>();
        if(primary.Direction is not null)candidates.Add(primary);
        if (early.Direction is { } direction && BankNiftyFailedAuctionPolicy.Rejection(bars,direction,interval) is null)
        {
            var freshness=BankNiftyEntryFreshnessPolicy.Evaluate(context,bars,direction,interval);
            var admission=SharedMarketContextPolicy.Select(context,bars,direction,EntryStrategyFamily.Continuation,interval);
            if(freshness.Permitted && admission.Permitted)candidates.Add(new(direction,early.Confidence,
                [..early.Reasons,..admission.Reasons]) {EntryRoute=EarlyContinuationEntryPolicy.Strategy});
        }
        if(bars[^1].Close!=bars[^1].Open)
        {
            var side=bars[^1].Close>bars[^1].Open?Direction.Buy:Direction.Sell;
            var structure=MarketStructureAnalyzer.Analyze(bars.TakeLast(20).ToArray());
            var aligned=structure.Strength>=.55m && (side==Direction.Buy?
                structure.Direction==MarketStructureDirection.Bullish:structure.Direction==MarketStructureDirection.Bearish);
            var recent=bars.TakeLast(15).ToArray();
            var atr=recent.Skip(1).Select((b,i)=>Math.Max(b.High-b.Low,Math.Max(Math.Abs(b.High-recent[i].Close),Math.Abs(b.Low-recent[i].Close)))).Average();
            foreach(var pattern in aligned?CompletedLevelRetestPolicy.Find(bars,side,atr):[])
            {
                var candidate=new IndexMomentumDecision(side,.55m,["A completed breakout held its original level through a multi-candle retest; the retest pivot is now reclaimed."])
                    {EntryRoute=EarlyContinuationEntryPolicy.Strategy,RetestPattern=pattern};
                candidates.Add(candidate);retests.Add(candidate,pattern);
            }
        }
        var range=RangePlaybookV2.EvaluatePriceContext(bars,context);
        if(range.Direction is {} rangeSide)candidates.Add(new(rangeSide,range.Confidence,range.Reasons)
            {EntryRoute="bank-range-edge-rejection"});
        var chosen=EntryOpportunityPolicy.Select("bank-nifty",bars,interval,candidates.Select(c=>
        {
            var route=new EntryOpportunityRoute<IndexMomentumDecision>(c,c.Direction!.Value,c.EntryRoute,
                c.EntryRoute=="momentum-breakout" && context.Direction is {} retained && retained!=c.Direction
                    ?EntryOpportunityPlaybook.Reversal:EntryOpportunityPolicy.Playbook(c.EntryRoute),
                c.EntryRoute=="bank-range-edge-rejection"?range.Stop:c.Direction==Direction.Buy?bars.TakeLast(5).Min(b=>b.Low):bars.TakeLast(5).Max(b=>b.High),
                MarketOptionPositionPolicy.ExitPlan("bank-nifty",BankNiftyFailedSetupCooldownPolicy.Strategy),
                MarketOptionPositionPolicy.AllowsTargetExtension(BankNiftyFailedSetupCooldownPolicy.Strategy));
            return retests.TryGetValue(c,out var pattern)?route with {Playbook=context.Direction is {} prior && prior!=c.Direction?
                EntryOpportunityPlaybook.Reversal:EntryOpportunityPlaybook.RangeEscape,Invalidation=pattern.Stop,
                AcceptanceLevel=pattern.Pivot,RetestPattern=pattern,MinimumEntry=c.Direction==Direction.Buy?pattern.Pivot:pattern.ChaseBoundary,
                MaximumEntry=c.Direction==Direction.Buy?pattern.ChaseBoundary:pattern.Pivot}:route;
        }),
            candidate =>
            {
                if (candidate.RetestPattern is null && interval == 60 &&
                    candidate.EntryRoute is EarlyContinuationEntryPolicy.Strategy or "momentum-breakout" &&
                    BankNiftyEntryFreshnessPolicy.InUnresolvedBalance(bars, context, candidate))
                    return new(false, "BalancedPullbackUnconfirmed",
                        ["Local EMA resumption is still inside a low-progress range. Wait for a close outside or a completed retest."]);
                return readiness?.Invoke(candidate) ?? new(true,"PatternConfirmed",[]);
            });
        unclaimed=!momentumClaimed && candidates.Count==0 && early.Direction is null;
        return chosen.Candidate is {} accepted?accepted with {Opportunity=chosen.Opportunity,Reasons=[..accepted.Reasons,..chosen.Reasons]}:
            primary with {Direction=null,Reasons=[..primary.Reasons,..chosen.Reasons]};
    }

    public static IndexMomentumDecision OfferPressure(IndexMomentumDecision incumbent, bool unclaimed,
        IReadOnlyList<StrategyPriceBar> bars, PressureWindow? frame,
        Func<IndexMomentumDecision,EntryOpportunityReadiness> readiness)
    {
        if (!unclaimed || incumbent.Direction != null || frame == null ||
            FuturesPressureEntryPolicy.Turn("bank-nifty",bars,frame) is not { Direction: { } side } turn ||
            BankNiftyFailedAuctionPolicy.Rejection(bars,side,60) != null) return incumbent;
        var context = SharedMarketContextPolicy.Analyze(bars,60);
        var admission = SharedMarketContextPolicy.Select(context,bars,side,EntryStrategyFamily.Continuation,60);
        if (!admission.Permitted || !BankNiftyEntryFreshnessPolicy.Evaluate(context,bars,side,60).Permitted)
            return incumbent;
        var candidate = new IndexMomentumDecision(side,turn.Confidence,[..turn.Reasons,..admission.Reasons])
            { EntryRoute = EarlyContinuationEntryPolicy.Strategy };
        var choice = EntryOpportunityPolicy.Select("bank-nifty",bars,60,
            [new EntryOpportunityRoute<IndexMomentumDecision>(candidate,side,candidate.EntryRoute,
                EntryOpportunityPlaybook.Continuation,side == Direction.Buy ? bars.TakeLast(5).Min(b=>b.Low) : bars.TakeLast(5).Max(b=>b.High),
                MarketOptionPositionPolicy.ExitPlan("bank-nifty",BankNiftyFailedSetupCooldownPolicy.Strategy),
                MarketOptionPositionPolicy.AllowsTargetExtension(BankNiftyFailedSetupCooldownPolicy.Strategy))],readiness);
        return choice.Opportunity is { } intent ? candidate with {
            Opportunity = FuturesPressureEntryPolicy.Bind(intent,frame,bars[^2]),
            Reasons = [..candidate.Reasons,..choice.Reasons] } : incumbent;
    }

    public static IndexMomentumDecision OfferRepeatedTurn(IndexMomentumDecision incumbent,bool unclaimed,
        NiftyPeerTurnEntryPolicy.Turn turn,decimal participation,int fills,IReadOnlyList<StrategyPriceBar> bars,
        Func<IndexMomentumDecision,EntryOpportunityReadiness> readiness)
    {
        if(!unclaimed || incumbent.Direction is not null || fills is <0 or >=3 || (float)participation<.099802166f ||
            bars.Count<2 || bars[^1].Close!=turn.Price)return incumbent;
        var candidate=new IndexMomentumDecision(turn.Direction,.55m,
            [FormattableString.Invariant($"Repeated Bank Nifty turn at pivot minute {turn.PivotMinute}; Nifty/Sensex mean participation {participation:P2}.")])
            {EntryRoute=RepeatedPeerTurn};
        var choice=EntryOpportunityPolicy.Select("bank-nifty",bars,60,
            [new EntryOpportunityRoute<IndexMomentumDecision>(candidate,turn.Direction,RepeatedPeerTurn,EntryOpportunityPlaybook.Reversal,
                turn.Pivot,MarketOptionPositionPolicy.ExitPlan("bank-nifty",BankNiftyFailedSetupCooldownPolicy.Strategy),
                MarketOptionPositionPolicy.AllowsTargetExtension(BankNiftyFailedSetupCooldownPolicy.Strategy))],readiness);
        return choice.Opportunity is {} intent ? candidate with {Opportunity=intent with {
            ExpiresAtUtc=intent.PatternAtUtc.AddMinutes(1).AddTicks(-1)},Reasons=[..candidate.Reasons,..choice.Reasons]} :
            incumbent with {Reasons=[..incumbent.Reasons,..choice.Reasons]};
    }

    public static decimal AtmStrike(decimal spot) => 100m*decimal.Round(spot/100m,0,MidpointRounding.AwayFromZero);
    public static bool MatchesResearchContract(DateOnly session,DateOnly? expiry,decimal? strike,decimal spot) =>
        spot>0 && expiry is {} ex && ex>session && ex<=session.AddDays(35) &&
        strike==AtmStrike(spot);
}
