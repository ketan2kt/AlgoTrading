using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Strategies;

public enum SignalEntryType { Market = 0, Limit = 1, Stop = 2 }

public sealed record StrategySignal(
    Guid SignalId, string StrategyId, string StrategyVersion, Guid InstrumentId,
    Direction Direction, SignalEntryType EntryType, decimal ProposedEntry,
    decimal ProposedStopLoss, decimal ProposedTarget, decimal RewardToRiskRatio,
    decimal Confidence, MarketRegime Regime, IReadOnlyList<string> SupportingReasons,
    IReadOnlyList<string> InvalidatingReasons, DateTimeOffset MarketDataTimestampUtc,
    DateTimeOffset ExpiresAtUtc)
{
    // Optional display evidence; only populated by a policy that used this exact index threshold.
    public decimal? IndexConfirmationLevel { get; init; }
    public decimal? RetestChaseBoundary { get; init; }
    public TradingSystem.Application.Execution.EntryOpportunity? Opportunity { get; init; }
}

public sealed record StrategyEvaluationContext(
    Guid InstrumentId, DateTimeOffset ObservedAtUtc, decimal CurrentPrice,
    decimal OpeningRangeHigh, decimal OpeningRangeLow, decimal RelativeVolume,
    MarketRegime Regime, Direction? RegimeBias, decimal RegimeConfidence,
    bool RegimeTradingPermitted, bool DataTradingPermitted,
    DateTimeOffset? LastSignalAtUtc, int TradesToday)
{
    public bool RelaxedNiftyEntries { get; init; }
    public int CandleIntervalSeconds { get; init; } = 60;
    public decimal Vwap { get; init; }
    public decimal FastEma { get; init; }
    public decimal SlowEma { get; init; }
    public decimal AtrPercent { get; init; }
    public IReadOnlyList<StrategyPriceBar> RecentCandles { get; init; } = [];
    public MarketStructureSnapshot MarketStructure { get; init; } = MarketStructureSnapshot.Unavailable;
    public IReadOnlyDictionary<string, int> TradesByStrategyToday { get; init; } =
        new Dictionary<string, int>(StringComparer.Ordinal);
}

public sealed record StrategyPriceBar(
    DateTimeOffset OpenTimeUtc, decimal Open, decimal High, decimal Low, decimal Close,
    decimal Volume = 0m);

public enum MarketStructureDirection { Unavailable = 0, Bullish = 1, Bearish = 2, Range = 3 }

public sealed record MarketStructureSnapshot(
    MarketStructureDirection Direction,
    decimal Strength,
    decimal RecentSwingHigh,
    decimal RecentSwingLow,
    int ConsecutiveDirectionalSwings)
{
    public static MarketStructureSnapshot Unavailable { get; } =
        new(MarketStructureDirection.Unavailable, 0m, 0m, 0m, 0);
}

public sealed record StrategyEvaluationResult(
    StrategySignal? Signal,
    IReadOnlyList<string> FailedConditions)
{
    // Decision-local evidence, not another tradable signal.
    internal Direction? SpentOpeningBreak { get; init; }
}

public interface ITradingStrategy
{
    IReadOnlyList<StrategySignal> ConfirmedAlternatives(StrategyEvaluationContext context,StrategySignal selected)=>[];
    string StrategyId { get; }
    string Version { get; }
    // Research fingerprints must distinguish different strategy options even
    // when the strategy implementation version is unchanged.
    string ConfigurationManifest => string.Empty;
    StrategySignal? Evaluate(StrategyEvaluationContext context);
    StrategyEvaluationResult EvaluateDetailed(StrategyEvaluationContext context);
}
