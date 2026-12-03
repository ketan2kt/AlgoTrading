namespace TradingSystem.Application.Execution;

// An observed input/clock event, not a recorded accepted trade. Both comparison
// arms receive the same clocks and native versions, then decide independently.
public sealed record HistoricalObservedEvaluation(DateTimeOffset AvailableAtUtc,
    DateTimeOffset CycleStartedAtUtc, string Market, string Engine,
    IReadOnlyList<HistoricalReplayBar> CompletedBars)
{
    public const string ClockVersion = "observed-evaluation-clock-v1";
    public Guid CycleId { get; init; }
    public IReadOnlyList<HistoricalReplayQuote> ObservedQuotes { get; init; } = [];
}

public sealed record HistoricalObservedEvaluationClock(string Market, string Engine,
    DateTimeOffset CycleStartedAtUtc, Guid CycleId);

public sealed record HistoricalObservedEvaluationContext(IReadOnlyList<HistoricalObservedEvaluationClock> Clocks)
{
    public bool AllowsEntry(string market) => Clocks.Any(x => x.Market == market && x.Engine == "regular");
    public bool AllowsManagement(string market) => Clocks.Any(x => x.Market == market &&
        (x.Engine == "positions" || market == "NIFTY" && x.Engine == "regular"));
    public DateTimeOffset? StartedAt(string market) => Clocks.Where(x => x.Market == market)
        .Select(x => (DateTimeOffset?)x.CycleStartedAtUtc).FirstOrDefault();
}
