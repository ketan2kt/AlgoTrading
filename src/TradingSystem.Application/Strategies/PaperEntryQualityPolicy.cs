using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Strategies;

public sealed record PaperEntryQualityDecision(bool Permitted, IReadOnlyList<string> Reasons);

public static class PaperEntryQualityPolicy
{
    public static PaperEntryQualityDecision Evaluate(
        MarketStructureQualitySnapshot structure,
        Direction candidateDirection,
        string strategyId = "",
        bool strongRegimeAligned = false,
        decimal regimeConfidence = 0m,
        decimal relativeVolume = 0m,
        bool relaxedNiftyEntries = false,
        IReadOnlyList<StrategyPriceBar>? completedBars = null)
    {
        ArgumentNullException.ThrowIfNull(structure);
        var reasons = new List<string>();

        if (relaxedNiftyEntries)
        {
            // Both single-signal and consensus EMA use this path before the
            // standard pass or the broader trial can approve the same setup.
            if (strategyId is ("ema-pullback-continuation" or "exploration-ema-pullback-continuation") &&
                structure.State != MarketStructureQualityState.Unavailable &&
                Execution.EntryConfidenceReview.EntryTiming(structure.MoveMaturityAtr) is { Points: 0 } timing)
                reasons.Add($"Nifty EMA entry timing 0/{timing.Weight}: {timing.Evidence}. Wait for a fresh setup.");

            var standard = Evaluate(structure, candidateDirection, strategyId,
                strongRegimeAligned, regimeConfidence, relativeVolume);
            if (standard.Permitted && reasons.Count == 0) return standard;
            if (structure.State == MarketStructureQualityState.MatureTrend &&
                strategyId.Contains("ema-pullback-continuation", StringComparison.Ordinal) &&
                completedBars is not null && Execution.FirstEntryTimingPolicy.HasUnresetImpulse(completedBars, candidateDirection))
                reasons.Add("The mature EMA continuation is still following an oversized impulse without a completed pullback; wait for a fresh resumption.");
            if (structure.State == MarketStructureQualityState.Unavailable)
                reasons.Add("Structure-quality inputs are unavailable.");
            if (structure.TrendEfficiency < .25m || structure.ChopScore > .65m ||
                structure.SwingConsistency < .35m)
                reasons.Add("Trial requires efficiency >=25%, chop <=65% and swing consistency >=35%.");
            if (structure.MoveMaturityAtr > 6m)
                reasons.Add("Trial move maturity exceeds 6 ATR.");
            if (structure.RoomToRiskRatio is < .60m)
                reasons.Add("Trial requires at least 0.60R of known structural room.");
            if (strategyId == Execution.NiftyFailedReboundPolicy.Id && candidateDirection == Direction.Sell)
            {
                // The rally being rejected should still be visible on the short chart.
                if (structure.ObservedBias != Direction.Buy || structure.RoomToRiskRatio is null)
                    reasons.Add("Failed rebound needs a prior rally and confirmed support below entry.");
            }
            else if (structure.ObservedBias is { } trialBias && trialBias != candidateDirection)
                reasons.Add($"Entry direction {candidateDirection} conflicts with short-term structure {trialBias}.");
            return new(reasons.Count == 0, reasons.Count == 0
                ? ["Broader Nifty entry trial structure thresholds passed."] : reasons.ToArray());
        }

        var balancedContinuation = strongRegimeAligned && regimeConfidence >= .65m &&
            relativeVolume >= .75m && structure.ObservedBias == candidateDirection &&
            structure.State is (MarketStructureQualityState.DevelopingTrend or
                MarketStructureQualityState.VolatilityTransition) &&
            structure.RoomToRiskRatio is >= .50m;

        if (!structure.WouldPermit)
            reasons.AddRange(structure.Reasons.Where(reason =>
                reason.Contains("chop", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("mature", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("conflicts", StringComparison.OrdinalIgnoreCase) ||
                (!balancedContinuation && reason.Contains("room", StringComparison.OrdinalIgnoreCase)) ||
                reason.Contains("twelve", StringComparison.OrdinalIgnoreCase)));

        var volatilityBreakout = structure.State == MarketStructureQualityState.VolatilityTransition &&
            (strategyId.Contains("opening-range-breakout", StringComparison.Ordinal) ||
             strategyId.Contains("momentum-expansion", StringComparison.Ordinal));
        if (structure.State is not (MarketStructureQualityState.CleanTrend or
            MarketStructureQualityState.DevelopingTrend) && !volatilityBreakout &&
            !balancedContinuation)
            reasons.Add($"Entry blocked in {structure.State}; a clean or developing trend is required.");

        if (structure.ObservedBias is { } bias && bias != candidateDirection)
            reasons.Add($"Entry direction {candidateDirection} conflicts with short-term structure {bias}.");

        return new(reasons.Count == 0, reasons.Distinct(StringComparer.Ordinal).ToArray());
    }
}
