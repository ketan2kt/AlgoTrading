using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Strategies;

public sealed class OpeningRangeBreakoutOptions
{
    public decimal BreakoutBufferPercent { get; init; } = 0.05m;
    public decimal MinimumRelativeVolume { get; init; } = 0.75m;
    public decimal MinimumRegimeConfidence { get; init; } = 0.50m;
    public decimal RewardToRiskRatio { get; init; } = 2m;
    public int SignalExpirySeconds { get; init; } = 30;
    public int CooldownMinutes { get; init; } = 30;
    public int MaximumTradesPerDay { get; init; } = 1;
    public bool EnforceDailyTradeLimit { get; init; } = true;
}

public sealed class OpeningRangeBreakoutStrategy(OpeningRangeBreakoutOptions options) : ITradingStrategy
{
    public string StrategyId => "opening-range-breakout";
    public string Version => "1.1.0";
    public string ConfigurationManifest =>
        System.Text.Json.JsonSerializer.Serialize(options);

    public StrategySignal? Evaluate(StrategyEvaluationContext context) => EvaluateDetailed(context).Signal;

    public StrategyEvaluationResult EvaluateDetailed(StrategyEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var failed = new List<string>();
        if (!context.DataTradingPermitted) failed.Add("Market data does not permit trading.");
        var technicalBullish = context.CurrentPrice > context.Vwap && context.FastEma > context.SlowEma;
        var technicalBearish = context.CurrentPrice < context.Vwap && context.FastEma < context.SlowEma;
        var technicalOverride = technicalBullish || technicalBearish;
        if (!context.RegimeTradingPermitted && !technicalOverride)
            failed.Add("Market regime does not permit trading and no EMA/VWAP breakout override is present.");
        if (context.RegimeConfidence < options.MinimumRegimeConfidence && !technicalOverride)
            failed.Add(FormattableString.Invariant(
                $"Regime confidence {context.RegimeConfidence * 100m:F0}% is below {options.MinimumRegimeConfidence * 100m:F0}%."));
        var minimumVolume = options.MinimumRelativeVolume *
            (context.RelaxedNiftyEntries ? NiftyEntryTrialProfile.VolumeScale : 1m);
        if (context.RelativeVolume < minimumVolume)
            failed.Add(FormattableString.Invariant(
                $"Relative futures volume {context.RelativeVolume:F2} is below {minimumVolume:F2}."));
        if (options.EnforceDailyTradeLimit && context.TradesToday >= options.MaximumTradesPerDay)
            failed.Add("Strategy daily trade limit reached.");
        var cooldown = options.CooldownMinutes *
            (context.RelaxedNiftyEntries ? NiftyEntryTrialProfile.CooldownScale : 1m);
        if (context.LastSignalAtUtc is not null &&
            context.ObservedAtUtc - context.LastSignalAtUtc < TimeSpan.FromMinutes((double)cooldown))
            failed.Add($"Strategy cooldown of {cooldown} minutes is active.");
        if (failed.Count > 0) return new(null, failed);
        if (context.OpeningRangeHigh <= context.OpeningRangeLow || context.CurrentPrice <= 0)
            throw new ArgumentException("Opening-range context is invalid.", nameof(context));

        var buffer = context.CurrentPrice * options.BreakoutBufferPercent / 100m *
            (context.RelaxedNiftyEntries ? NiftyEntryTrialProfile.BreakoutBufferScale : 1m);
        var bullishRegime = context.RegimeBias == Direction.Buy && context.Regime is
                MarketRegime.StrongBullishTrend or MarketRegime.WeakBullishTrend or
                MarketRegime.GapUpContinuation or MarketRegime.GapDownReversal or
                MarketRegime.HighVolatilityExpansion;
        var bearishRegime = context.RegimeBias == Direction.Sell && context.Regime is
                MarketRegime.StrongBearishTrend or MarketRegime.WeakBearishTrend or
                MarketRegime.GapDownContinuation or MarketRegime.GapUpRejection or
                MarketRegime.HighVolatilityExpansion;
        var bullish = context.CurrentPrice > context.OpeningRangeHigh + buffer &&
                      (bullishRegime || technicalBullish);
        var bearish = context.CurrentPrice < context.OpeningRangeLow - buffer &&
                      (bearishRegime || technicalBearish);
        if (!bullish && !bearish)
            return new(null,
                ["Price and regime direction do not form a confirmed opening-range breakout."]);

        var direction = bullish ? Direction.Buy : Direction.Sell;
        // An opening break is not new evidence on every subsequent close.
        // In an exhausted move it must actually be crossing now. Independent
        // retests still qualify on their own evidence, without a spurious vote.
        if (context.RelaxedNiftyEntries && context.RecentCandles.Count >= 12 &&
            (bullish ? context.RecentCandles[^2].Close > context.OpeningRangeHigh + buffer
                     : context.RecentCandles[^2].Close < context.OpeningRangeLow - buffer) &&
            NiftyRangeEntry.Exhausted(context, direction))
            return new(null, ["Opening break already spent at zero timing; wait for a fresh crossing or held retest."])
                { SpentOpeningBreak = direction };
        var entry = context.CurrentPrice;
        var stop = bullish ? context.OpeningRangeLow : context.OpeningRangeHigh;
        var risk = Math.Abs(entry - stop);
        if (risk <= 0) return new(null, ["The proposed stop does not define positive risk."]);
        var target = bullish ? entry + risk * options.RewardToRiskRatio : entry - risk * options.RewardToRiskRatio;
        var confidence = Math.Clamp(0.50m + context.RegimeConfidence * 0.30m +
            Math.Clamp(context.RelativeVolume, 0m, 1m) * 0.20m, 0m, 1m);
        var signal = new StrategySignal(Guid.NewGuid(), StrategyId, Version, context.InstrumentId,
            direction, SignalEntryType.Market, entry, stop, target, options.RewardToRiskRatio,
            confidence,
            context.Regime,
            ["Opening range broken with buffer.",
             "Futures volume confirms direction.",
             context.RegimeBias == direction ? "Regime direction confirms the breakout." :
                 "EMA 9/21 and VWAP alignment overrode lagging regime direction."],
            ["Price returns inside opening range.", "Market-data or regime permission is withdrawn."],
            context.ObservedAtUtc.ToUniversalTime(),
            context.ObservedAtUtc.AddSeconds(options.SignalExpirySeconds).ToUniversalTime())
        {
            IndexConfirmationLevel = bullish ? context.OpeningRangeHigh + buffer : context.OpeningRangeLow - buffer
        };
        return new(signal, []);
    }
}
