using TradingSystem.Application.Execution;
using TradingSystem.Application.Diagnostics;

namespace TradingSystem.Application.MarketData;

public sealed record WorkspaceCandle(
    DateTimeOffset OpenTimeUtc,
    int IntervalSeconds,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume,
    bool IsClosed);

public sealed record WorkspaceVolumeBar(
    DateTimeOffset OpenTimeUtc,
    long Volume,
    bool IsClosed);

public sealed record WorkspaceChartEntry(
    Guid TradeId,
    DateTimeOffset EntryTimeUtc,
    string Contract,
    string Side,
    decimal EntryPrice,
    DateTimeOffset? ExitTimeUtc = null,
    decimal? ExitPrice = null);

public sealed record WorkspaceTradeOverlay(
    Guid SignalId,
    string Strategy,
    string Direction,
    DateTimeOffset SignalTimeUtc,
    decimal Entry,
    decimal StopLoss,
    decimal Target,
    string Status,
    int? Quantity,
    decimal? FillPrice,
    string? ExecutionInstrument,
    string? ExecutionInstrumentType,
    DateOnly? ExecutionExpiry,
    decimal? ExecutionStrike,
    int? ExecutionLotSize,
    int? ExecutionMaximumLots,
    decimal? ExecutionProposedEntry,
    decimal? ExecutionOneLotRisk,
    decimal? ExecutionStopLoss,
    decimal? ExecutionTarget,
    decimal? ExecutionRiskAmount,
    decimal? ExecutionCapitalExposure,
    IReadOnlyList<string> RejectionReasons,
    string LifecycleStatus,
    decimal? CurrentOptionPrice,
    decimal? ExitPrice,
    decimal? RealisedPnl,
    decimal? UnrealisedPnl,
    DateTimeOffset? EntryTimeUtc,
    DateTimeOffset? ExitTimeUtc,
    decimal? MaximumFavourablePnl,
    decimal? MaximumAdverseLoss,
    decimal? StrategyPremiumStop = null,
    decimal? BrokerAcknowledgedStop = null,
    IReadOnlyList<string>? EntryEvidence = null,
    decimal? GrossRealisedPnl = null,
    decimal? RealisedCosts = null,
    WorkspaceExitBreakdown? ExitBreakdown = null,
    WorkspacePnlEstimate? OpenPnlEstimate = null,
    WorkspaceQuoteMark? QuoteMark = null,
    DateTimeOffset? PositionAtUtc = null, string? ExitDisplayLabel = null,
    EntryConfidence? EntryConfidence = null);

// Presentation clocks: never substituted for policy/execution clocks.
public sealed record WorkspaceQuoteMark(string Status, string? Provider,
    DateTimeOffset? SourceAtUtc, DateTimeOffset? ReceivedAtUtc, DateTimeOffset EvaluatedAtUtc);
public sealed record WorkspacePositionValuation(Guid TradeId, DateTimeOffset PositionAtUtc,
    DateTimeOffset? ClosedAtUtc, decimal? Price, WorkspacePnlEstimate? Pnl, WorkspaceQuoteMark Quote,
    int Quantity, decimal EntryPrice);
public sealed record WorkspaceValuationSnapshot(string Market, DateTimeOffset ReadAtUtc,
    DateTimeOffset ObservedAtUtc, IReadOnlyList<WorkspacePositionValuation> Positions)
{
    public WorkspaceIndexQuote? IndexQuote { get; init; }
}
public sealed record WorkspaceIndexQuote(string Market, decimal Price, string Provider,
    DateTimeOffset SourceAtUtc, DateTimeOffset ReceivedAtUtc)
{
    public IReadOnlyList<WorkspaceFuturesPressure>? FuturesPressure { get; init; }
    public IReadOnlyList<WorkspaceBookPressure>? BookPressure { get; init; }
}
public sealed record WorkspaceBookPressure(int Minutes, DateTimeOffset AsOfUtc, string Provider, string Contract,
    int BidPercent, int ChangedSeconds, int MinimumCoverage);
// Display estimates only. Confidence describes the sample, never the next price move.
public sealed record WorkspaceFuturesPressure(int Minutes, DateTimeOffset OpenUtc, DateTimeOffset AsOfUtc,
    string Provider, string Contract, int? BuyPercent, string Confidence, int CoveragePercent, int Samples)
{
    public bool OptionsConfirmed { get; init; }
}
public interface IWorkspaceIndexQuoteSink
{
    WorkspaceIndexQuote? Read(string market);
    void Observe(TradingSystem.Application.Broker.GrowwQuoteRequest request,
        TradingSystem.Application.Broker.GrowwQuote quote, DateTimeOffset receivedAtUtc);
}
public interface IWorkspaceValuationSnapshots
{
    Task<WorkspaceValuationSnapshot> GetAsync(string market, CancellationToken token);
}
public interface IWorkspaceValuationReader
{
    Task<WorkspaceValuationSnapshot> GetAsync(string market, CancellationToken token);
}

public sealed record WorkspacePnlEstimate(decimal Gross, decimal Costs, decimal Net);

public sealed record WorkspaceExitFill(string Kind, int Quantity, decimal Price);
public sealed record WorkspaceExitBreakdown(decimal? AveragePrice, bool Complete,
    IReadOnlyList<WorkspaceExitFill> Fills);

public sealed record WorkspaceStrategyEvaluation(
    Guid EvaluationId,
    DateTimeOffset CandleTimeUtc,
    string Strategy,
    string Outcome,
    decimal CurrentPrice,
    decimal OpeningRangeHigh,
    decimal OpeningRangeLow,
    decimal Vwap,
    decimal FastEma,
    decimal SlowEma,
    decimal AtrPercent,
    decimal RelativeFuturesVolume,
    string Regime,
    string? RegimeBias,
    decimal RegimeConfidence,
    IReadOnlyList<string> FailedConditions,
    Guid? SignalId,
    string? OptionSymbol,
    string? OptionType,
    DateOnly? OptionExpiry,
    decimal? OptionStrike,
    decimal? OptionPremium,
    decimal? RealisedPnl,
    string? ShadowStructureState,
    decimal? ShadowTrendQuality,
    bool? ShadowWouldPermit,
    IReadOnlyList<string> ShadowEvidence);

public sealed record TradingWorkspaceSnapshot(
    string Instrument,
    string Exchange,
    string Timeframe,
    string Mode,
    string FeedStatus,
    bool IsLive,
    bool IsFresh,
    DateTimeOffset? LastMarketTimestampUtc,
    DateTimeOffset ObservedAtUtc,
    string? StatusMessage,
    IReadOnlyList<WorkspaceCandle> Candles,
    IReadOnlyList<WorkspaceTradeOverlay> Overlays,
    IReadOnlyList<WorkspaceStrategyEvaluation> Evaluations,
    PaperAutomationSnapshot PaperAutomation,
    IReadOnlyList<WorkspaceVolumeBar>? FuturesVolume = null,
    DailyResearchPipelineReportV2? Research = null,
    IReadOnlyList<OperationalAutomationReport>? OperationalReports = null,
    string? MarketCode = null,
    WorkspaceEngineRead? EngineRead = null,
    WorkspacePreviousClose? PreviousSessionClose = null,
    IReadOnlyList<WorkspaceChartEntry>? HistoricalChartEntries = null,
    WorkspaceChartDisplay? ChartDisplay = null,
    string PaperMarketDataSource = "Groww",
    WorkspaceCompletedPnl? CompletedTradePnl = null);

public sealed record WorkspaceCompletedPnl(DateOnly TradingDate, decimal NetPnl, int TradeCount);

public sealed record WorkspaceChartDisplay(string Source, bool IsFresh, DateTimeOffset? TimestampUtc, decimal? LastPrice,
    bool? QuoteIsFresh = null, bool? CandlesAreFresh = null, DateTimeOffset? EvaluatedAtUtc = null,
    DateTimeOffset? LatestCandleEndUtc = null);

public sealed record WorkspacePreviousClose(decimal Price, DateOnly SessionDate);

public sealed record WorkspaceEngineRead(DateTimeOffset CandleTimeUtc, string Outcome, string? Reason,
    decimal? IndexConfirmationLevel = null);

public interface ITradingWorkspaceReader
{
    Task<TradingWorkspaceSnapshot> GetAsync(string market, int candleCount, CancellationToken cancellationToken);
    Task<TradingWorkspaceSnapshot> GetNiftyAsync(int candleCount, CancellationToken cancellationToken);
}

public interface ILiveMarketDataPublisher
{
    Task PublishValuationAsync(WorkspaceValuationSnapshot value, CancellationToken token) => Task.CompletedTask;
    Task PublishIndexQuoteAsync(WorkspaceIndexQuote value, CancellationToken token) => Task.CompletedTask;
    Task PublishAsync(string market, TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken);
    Task PublishNiftyAsync(TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken);
}

public sealed class NullLiveMarketDataPublisher : ILiveMarketDataPublisher
{
    public Task PublishAsync(string market, TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken) =>
        Task.CompletedTask;
    public Task PublishNiftyAsync(TradingWorkspaceSnapshot snapshot, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
