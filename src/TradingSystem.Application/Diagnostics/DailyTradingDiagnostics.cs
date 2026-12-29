namespace TradingSystem.Application.Diagnostics;

public static class DailyAnalysisAvailabilityPolicy
{
    public static TimeOnly AvailableAt { get; } = new(15, 15);

    public static DateTimeOffset AvailableAtUtc(DateOnly tradingDate) =>
        new DateTimeOffset(tradingDate.ToDateTime(AvailableAt), TimeSpan.FromHours(5.5))
            .ToUniversalTime();

    public static bool IsAvailable(DateOnly requestedDate, DateOnly today, DateTimeOffset nowUtc) =>
        requestedDate < today || nowUtc >= AvailableAtUtc(today);
}

public interface IDailyTradingDiagnosticsReader
{
    Task<IReadOnlyList<DateOnly>> ReadSessionDatesAsync(DateOnly from, DateOnly through, CancellationToken token);
    Task<DailyTradingDiagnosticsReport> ReadWithTimelineAsync(DateOnly tradingDate, CancellationToken token)
        => ReadAsync(tradingDate, "all", token);
    Task<DailyTradingDiagnosticsReport> ReadAsync(
        DateOnly tradingDate,
        string market,
        CancellationToken cancellationToken);
}

public sealed record DailyTradingDiagnosticsReport(
    DateOnly TradingDate,
    string Market,
    DateTimeOffset GeneratedAtUtc,
    DailyTradingDiagnosticsSummary Summary,
    IReadOnlyList<DailyTradingFeedStatus> Feeds,
    IReadOnlyList<DailyTradingDecision> Decisions,
    IReadOnlyList<DailyTradingTrade> Trades,
    IReadOnlyList<DailyTradingSystemEvent> SystemEvents,
    IReadOnlyList<string> TelemetryWarnings)
{
    public IReadOnlyList<ExpansionPairObservation> ExpansionPairObservations { get; init; } = [];
    public IReadOnlyList<EngineEvidenceCoverage> EngineEvidenceCoverage { get; init; } = [];
    public IReadOnlyList<DailyEngineHealth> EngineHealth { get; init; } = [];
    public IReadOnlyList<DailyExecutionReview> ExecutionReview { get; init; } = [];
    public IReadOnlyList<DailyShadowExecution> ShadowExecution { get; init; } = [];
    public DailyLivePnlSummary? LivePnl { get; init; }
    public PaperSessionTimeline? Timeline { get; init; }
    public DailyProfitReview? ProfitReview { get; init; }
    public IReadOnlyList<DailySwingConfidence> SwingConfidence { get; init; } = [];
    public DailyCapitalSummary? CapitalSummary { get; init; }
    public DailyStrategyReview? StrategyReview { get; init; }
}

// A read on the execution route and a broker-specific offer, never a fill.
public sealed record DailyShadowExecution(
    Guid SourceId, string Market, string Strategy, string Symbol, int Quantity, decimal PaperPrice,
    DateTimeOffset DecisionAtUtc, string Broker, long? PaperMs, long? RouteMs, long? ReadyMs,
    decimal? Ask, long? Available, decimal? EstimatedSlippage, string RouteStatus, string BookStatus,
    DateTimeOffset? ReceivedAtUtc, DateTimeOffset? SourceAtUtc);

public sealed record PaperSessionTimeline(IReadOnlyList<PaperTimelineTrade> Trades, string? UnavailableReason = null, string? CoverageNote = null);
public sealed record PaperTimelineTrade(Guid Id, DateTimeOffset From, DateTimeOffset To, decimal FinalGross,
    int Sign, bool Verified, IReadOnlyList<PaperTimelineEvent> Events, IReadOnlyList<PaperTimelineMark> Marks);
public sealed record PaperTimelineEvent(DateTimeOffset At, string Kind, int Units, decimal Price);
public sealed record PaperTimelineMark(DateTimeOffset At, decimal Price, DateTimeOffset? SourceAt)
{
    public string? Source { get; init; }
}

public sealed record DailyExecutionReview(Guid TradeId, string Market, string Symbol,
    string IntentStatus, string Finding, DateTimeOffset? ObservedAtUtc,
    double? PaperToIntentSeconds, double? IntentToSubmittedSeconds)
{
    public string? EntryRoute { get; init; }
    public EntryTimingReview? EntryTiming { get; init; }
    public IReadOnlyList<StopComparisonRow> StopHistory { get; init; } = [];
    public LivePnlComparison? Pnl { get; init; }
}

// Broker fill *observation* is an upper bound on execution, never an exchange timestamp.
public sealed record EntryTimingReview(double? CloseToSignalMs, double? SignalToApprovalMs,
    double? ApprovalToPaperMs, double? SignalToPaperMs, double? PaperToSendMs,
    double? SendToAcknowledgementMs, double? SendToFullFillObservedMs,
    double? ApprovalToFullFillObservedMs, double? SignalToFullFillObservedMs)
{
    public bool? SignalToPaperWithinTwoSeconds => Within(SignalToPaperMs);
    public bool? ApprovalToFullFillObservedWithinTwoSeconds => Within(ApprovalToFullFillObservedMs);
    public bool? SignalToFullFillObservedWithinTwoSeconds => Within(SignalToFullFillObservedMs);
    private static bool? Within(double? ms) => ms.HasValue ? ms.Value is >= 0 and <= 2000 : null;
}

public sealed record LivePnlComparison(string Status, string Reason, int? ClosedUnits = null,
    decimal? LiveGross = null, decimal? EstimatedCharges = null, decimal? MatchedPaperGross = null)
{
    public decimal? EstimatedNet => LiveGross - EstimatedCharges;
    public decimal? ExecutionDifference => LiveGross - MatchedPaperGross;
    public decimal? EntryDifference { get; init; }
    public decimal? ExitDifference { get; init; }
}
public sealed record DailyLivePnlSummary(int Confirmed, int Comparable, int PaperOnly, int NotFilled,
    int Open, int Incomplete, decimal? ConfirmedGrossSubtotal, decimal? EstimatedNetSubtotal,
    decimal? MatchedPaperGrossSubtotal, decimal? MatchedExecutionDifference);

public sealed record StopComparisonRow(DateTimeOffset? PaperAt, decimal? PaperStop, int? PaperQuantity,
    DateTimeOffset? ConfirmedAt, decimal? BrokerStop, int? BrokerQuantity, string? OrderId,
    double? SecondsToConfirmation, DateTimeOffset? FillObservedAt, decimal? FillPrice, int? FillQuantity, string Finding)
{
    public double? SecondsBeforeCall { get; init; }
    public double? SecondsInCallAndVerification { get; init; }
}

public sealed record EngineEvidenceCoverage(string EngineKey, int Records,
    DateTimeOffset FirstAtUtc, DateTimeOffset LastAtUtc);

// Counts are observations (including retries), never inferred trades or lost P&L.
public sealed record DailyEngineHealth(string Market, string? CoverageWarning,
    IReadOnlyList<DailyEngineIssue> Issues)
{
    public int Observations => Issues.Sum(issue => issue.Count);
    public string Status => Issues.Count > 0 ? "Attention" :
        CoverageWarning is not null ? "Unverified" : "No issues recorded";
}

public sealed record DailyEngineIssue(string Engine, string Phase, string Code, string Description,
    int Count, DateTimeOffset FirstAtUtc, DateTimeOffset LastAtUtc, string Source, long? MaxElapsedMs);

public sealed record EngineEvidencePage(DateOnly TradingDate, string Market,
    int Offset, int? NextOffset, IReadOnlyList<DailyTradingSystemEvent> Records);

public interface IEngineEvidenceReader
{
    Task<EngineEvidencePage> ReadAsync(DateOnly tradingDate, string market, int offset,
        int limit, CancellationToken cancellationToken);
}

public sealed record ExpansionPairObservation(
    string Market,
    DateTimeOffset ObservedAtUtc,
    string EvidenceJson);

public sealed record DailyTradingDiagnosticsSummary(
    int DecisionCount,
    int AcceptedDecisionCount,
    int RejectedDecisionCount,
    IReadOnlyDictionary<string, int> Outcomes,
    int CompletedTradeCount,
    int OpenTradeCount,
    int Wins,
    int Losses,
    decimal GrossPnl,
    decimal Costs,
    decimal NetRealisedPnl,
    DateTimeOffset? FirstDecisionAtUtc,
    DateTimeOffset? LastDecisionAtUtc,
    DateTimeOffset? LastCandleAtUtc)
{
    public int InformationalDecisionCount { get; init; }
    public int NoSetupDecisionCount { get; init; }
    public int MirroredDecisionCount { get; init; }
    public string DecisionCountBasis { get; init; } = "Entry gate events, not unique setups or trades.";
}

public sealed record DailyTradingFeedStatus(
    string Provider,
    bool IsAvailable,
    DateTimeOffset? LastSuccessAtUtc,
    DateTimeOffset? LastFailureAtUtc,
    string? ErrorCode,
    DateTimeOffset UpdatedAtUtc);

public sealed record DailyTradingDecision(
    string Market,
    string Source,
    DateTimeOffset CandleTimeUtc,
    string Outcome,
    decimal Confidence,
    string? Regime,
    string? Bias,
    decimal? Price,
    string EvidenceJson,
    Guid? SignalId);

public sealed record DailySwingConfidence(string Market, Guid TradeId, string Symbol,
    DateTimeOffset ClosedAtUtc, decimal NetRealisedPnl, Execution.EntryConfidence? EntryConfidence);

public sealed record DailyTradingTrade(
    string Market,
    string Source,
    Guid TradeId,
    Guid? SignalId,
    string Symbol,
    string Strategy,
    string Direction,
    int Quantity,
    decimal EntryPrice,
    decimal ExitOrCurrentPrice,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset? ClosedAtUtc,
    string Status,
    string? ExitReason,
    decimal GrossPnl,
    decimal Costs,
    decimal NetRealisedPnl,
    decimal? MaximumFavourableExcursion,
    DateTimeOffset? MaximumFavourableExcursionAtUtc,
    decimal? MaximumAdverseExcursion,
    DateTimeOffset? MaximumAdverseExcursionAtUtc,
    string ExcursionCoverage = "Unknown",
    int ExcursionSampleCount = 0)
{
    public string? ExitDisplayLabel { get; init; }
    public bool HasPositionResearchLink { get; init; }
    public Execution.EntryConfidence? EntryConfidence { get; init; }
    public IReadOnlyList<DailyProtectionReceipt> ProtectionReceipts { get; init; } = [];
}

public sealed record DailyProtectionReceipt(DateTimeOffset AtUtc, string Policy, string Stage,
    decimal? FloorNet, decimal? StopPrice, decimal? DecisionBid, bool Triggered, string? Version);

public sealed record DailyTradingSystemEvent(
    DateTimeOffset OccurredAtUtc,
    string Severity,
    string EventType,
    string Message,
    string? DetailsJson);
