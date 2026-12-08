using TradingSystem.Application.Strategies;

namespace TradingSystem.Application.Execution;

public static class SensexEntryOpportunityReadiness
{
    public static EntryOpportunityReadiness Assess(SensexEntrySelection selection,IReadOnlyList<StrategyPriceBar> bars,
        IReadOnlyList<StrategyPriceBar> previous,SensexSetupLifecycle lifecycle,decimal vwap,int interval,DateTimeOffset? evaluatedAtUtc=null)
    {
        var side=selection.Candidate.Direction!.Value;
        if(!selection.Supplemental && (lifecycle.Direction!=side || !SensexSetupLifecyclePolicy.AllowsChampionEntry(lifecycle)))
            return new(false,"SetupLifecycle",lifecycle.Evidence);
        var recent=bars.TakeLast(15).ToArray();
        var atr=recent.Skip(1).Select((b,i)=>Math.Max(b.High-b.Low,Math.Max(Math.Abs(b.High-recent[i].Close),
            Math.Abs(b.Low-recent[i].Close)))).DefaultIfEmpty(0m).Average();
        if(atr<=0m)return new(false,"AtrUnavailable",[]);
        var adaptive=SensexAdaptiveSetupPolicy.Assess(bars,side,atr,Math.Abs(bars[0].Open-bars[0].Close)>atr);
        if(!selection.Supplemental && !SensexAdaptiveSetupPolicy.AllowsMomentumEntry(adaptive))
            return new(false,"AdaptiveSetup",adaptive.Concerns);
        var opening=bars.Take(3).ToArray();var high=opening.Max(b=>b.High);var low=opening.Min(b=>b.Low);
        var structure=MarketStructureQualityAnalyzer.Analyze(bars,side,bars[^1].Close,vwap,atr/bars[^1].Close*100m,high,low);
        var gate=NiftyPreQuoteEntryGatePolicy.Evaluate(TimeOnly.FromDateTime((evaluatedAtUtc??bars[^1].OpenTimeUtc.AddSeconds(interval))
            .ToOffset(TimeSpan.FromHours(5.5)).DateTime),bars,previous,side,structure,
            MultiTimeframeDecisionPolicy.Analyze(bars,side,high,low),interval,atr,high,low,strategy:selection.Candidate.Strategy);
        return new(gate.Permitted,gate.Permitted?"Ready":gate.RejectionOutcome,gate.Reasons);
    }
}
