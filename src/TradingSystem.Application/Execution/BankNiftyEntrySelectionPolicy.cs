using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Keep Bank's primary and supplemental entry routes identical in production and
// replay. The position strategy remains stable for protection/cooldown ownership.
public static class BankNiftyEntrySelectionPolicy
{
    public const string Version = "bank-entry-selection-v2-body-reclaim/" + EarlyContinuationEntryPolicy.Version + "/" + EarlyContinuationEntryPolicy.BodyReclaimVersion;
    public static IndexMomentumDecision Evaluate(IReadOnlyList<Candle> candles)
    {
        var primary = IndexMomentumBreakoutPolicy.EvaluateBankNifty(candles);
        if (primary.Direction is not null || candles.Count < 12) return primary;
        var bars = candles.Select(c => new StrategyPriceBar(c.OpenTimeUtc,
            c.Open, c.High, c.Low, c.Close)).ToArray();
        var interval = candles[^1].IntervalSeconds;
        var context = SharedMarketContextPolicy.Analyze(bars, interval);
        var early = EarlyContinuationEntryPolicy.Evaluate(bars);
        if (early.Direction is null) early = EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars);
        if (early.Direction is not { } direction) return primary;
        if (BankNiftyFailedAuctionPolicy.Rejection(bars, direction, interval) is not null) return primary;
        var freshness = BankNiftyEntryFreshnessPolicy.Evaluate(context, bars, direction, interval);
        if (!freshness.Permitted)
            return primary with { Reasons = [.. primary.Reasons, .. freshness.Reasons] };
        var admission = SharedMarketContextPolicy.Select(context, bars, direction, EntryStrategyFamily.Continuation, interval);
        return admission.Permitted ? new(direction, early.Confidence, [.. early.Reasons, .. admission.Reasons])
            { EntryRoute = EarlyContinuationEntryPolicy.Strategy } : primary;
    }
}
