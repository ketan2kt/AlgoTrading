using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Keep Bank's primary and supplemental entry routes identical in production and
// replay. The position strategy remains stable for protection/cooldown ownership.
public static class BankNiftyEntrySelectionPolicy
{
    public const string Version = "bank-entry-selection-v4-newly-confirmed-held-base/" + EntryOpportunityPolicy.Version + "/" + EarlyContinuationEntryPolicy.Version + "/" + EarlyContinuationEntryPolicy.BodyReclaimVersion + "/" + EarlyContinuationEntryPolicy.HeldBaseVersion;
    public static IndexMomentumDecision Evaluate(IReadOnlyList<Candle> candles,
        Func<IndexMomentumDecision,EntryOpportunityReadiness>? readiness=null)
    {
        var primary = IndexMomentumBreakoutPolicy.EvaluateBankNifty(candles);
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
            readiness??(_=>new(true,"PatternConfirmed",[])));
        return chosen.Candidate is {} accepted?accepted with {Opportunity=chosen.Opportunity,Reasons=[..accepted.Reasons,..chosen.Reasons]}:
            primary with {Direction=null,Reasons=[..primary.Reasons,..chosen.Reasons]};
    }
}
