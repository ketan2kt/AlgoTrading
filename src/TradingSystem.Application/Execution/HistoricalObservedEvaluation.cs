namespace TradingSystem.Application.Execution;

// An observed input/clock event, not a recorded accepted trade. Both comparison
// arms receive the same clocks and native versions, then decide independently.
public sealed record HistoricalObservedEvaluation(DateTimeOffset AvailableAtUtc,
    DateTimeOffset CycleStartedAtUtc, string Market, string Engine,
    IReadOnlyList<HistoricalReplayBar> CompletedBars)
{
    public const string ClockVersion = "observed-evaluation-clock-v2-phases";
    public Guid CycleId { get; init; }
    public Guid ProcessInstanceId { get; init; }
    public ReplayBankTrailInputs? BankTrailInputs { get; init; }
    public ReplayUnderlyingInputClock? InvalidationClock { get; init; }
    public ReplayUnderlyingInputClock? ContinuationClock { get; init; }
    public IReadOnlyList<HistoricalReplayQuote> ObservedQuotes { get; init; } = [];
    public IReadOnlyList<string> UnavailableQuoteSymbols { get; init; } = [];
    public bool EvaluateEntry { get; init; } = true;
    public IReadOnlyList<string>? ManagedSymbols { get; init; }
    public IReadOnlyList<string> ExcludedManagedSymbols { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<HistoricalReplayBar>> ExactInputBars { get; init; } =
        new Dictionary<string, IReadOnlyList<HistoricalReplayBar>>(StringComparer.Ordinal);
}

public sealed record HistoricalObservedEvaluationClock(string Market, string Engine,
    DateTimeOffset CycleStartedAtUtc, Guid CycleId)
{
    public Guid ProcessInstanceId { get; init; }
    public ReplayBankTrailInputs? BankTrailInputs { get; init; }
    public ReplayUnderlyingInputClock? InvalidationClock { get; init; }
    public ReplayUnderlyingInputClock? ContinuationClock { get; init; }
    public bool EvaluateEntry { get; init; } = true;
    public IReadOnlyList<string>? ManagedSymbols { get; init; }
    public IReadOnlyList<string> ExcludedManagedSymbols { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<HistoricalReplayBar>> ExactInputBars { get; init; } =
        new Dictionary<string, IReadOnlyList<HistoricalReplayBar>>(StringComparer.Ordinal);
}

public sealed record HistoricalObservedEvaluationContext(IReadOnlyList<HistoricalObservedEvaluationClock> Clocks)
{
    public bool AllowsEntry(string market) => Clocks.Any(x => x.Market == market && x.Engine == "regular" && x.EvaluateEntry);
    public bool AllowsManagement(string market, string? symbol = null) => Clocks.Any(x => x.Market == market &&
        (x.Engine == "positions" || market == "NIFTY" && x.Engine == "regular") &&
        (symbol is null || (x.ManagedSymbols is null || x.ManagedSymbols.Contains(symbol, StringComparer.Ordinal)) &&
            !x.ExcludedManagedSymbols.Contains(symbol, StringComparer.Ordinal)));
    public DateTimeOffset? StartedAt(string market) => Clocks.Where(x => x.Market == market)
        .Select(x => (DateTimeOffset?)x.CycleStartedAtUtc).FirstOrDefault();
    public IReadOnlyList<HistoricalReplayBar>? BarsFor(string market, string series) => Clocks.Where(x => x.Market == market &&
        x.ExactInputBars.ContainsKey(series)).Select(x => x.ExactInputBars[series]).LastOrDefault();
    public ReplayBankTrailInputs? TrailFor(string market, string symbol) => Clocks.Where(x => x.Market == market &&
        x.BankTrailInputs?.Symbol == symbol).Select(x => x.BankTrailInputs).LastOrDefault();
    public Guid ProcessFor(string market) => Clocks.Where(x => x.Market == market).Select(x => x.ProcessInstanceId).LastOrDefault();
    public ReplayUnderlyingInputClock? UnderlyingClockFor(string market, bool continuation = false) =>
        Clocks.Where(x => x.Market == market).Select(x => continuation ? x.ContinuationClock : x.InvalidationClock).LastOrDefault();
}
