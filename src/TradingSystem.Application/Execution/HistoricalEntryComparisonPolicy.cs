namespace TradingSystem.Application.Execution;

// An independently evaluated original policy, not the accepted trade ledger,
// identifies the first economically actionable entry-path divergence. Alternate
// quotes cannot manufacture unrelated earlier trades in the comparison baseline.
public sealed class HistoricalEntryComparisonPolicy(string market,
    IHistoricalReplayPortfolioPolicy original, IHistoricalReplayPortfolioPolicy revised,
    Action<DateTimeOffset, string, IReadOnlyList<HistoricalReplayCandidate>, IReadOnlyList<HistoricalReplayCandidate>>? changed = null)
    : IHistoricalReplayPortfolioPolicy
{
    public bool Diverged { get; private set; }
    public string CodeVersion => revised.CodeVersion;
    public string ConfigurationManifest => revised.ConfigurationManifest;
    public bool ProductionPolicyParityVerified => original.ProductionPolicyParityVerified && revised.ProductionPolicyParityVerified;
    public string? ObservedInputClockVersion => revised.ObservedInputClockVersion;

    public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame)
    {
        if (Diverged) return revised.Evaluate(frame);
        var before = original.Evaluate(frame);
        var after = revised.Evaluate(frame);
        var removed = before.Except(after).ToArray();
        var introduced = after.Except(before).ToArray();
        // A rejected original request with no submission clock never became a
        // trade in either path. It must not unlock arbitrary alternate entries.
        if (introduced.Length > 0 || removed.Any(x => frame.Market.ObservedEvaluation?.ExecutionAt(market, x.Symbol, "Entry") is not null))
        {
            Diverged = true;
            changed?.Invoke(frame.Market.AvailableAtUtc, market, before, after);
        }
        return after;
    }

    private T Query<T>(Func<IHistoricalReplayPortfolioPolicy, T> query)
    {
        if (!Diverged) _ = query(original);
        return query(revised);
    }
    public IReadOnlyList<HistoricalReplayStopUpdate> EvaluateStopUpdates(HistoricalReplayPortfolioFrame frame) => Query(x => x.EvaluateStopUpdates(frame));
    public IReadOnlyList<HistoricalReplayPartialExit> EvaluatePartialExits(HistoricalReplayPortfolioFrame frame) => Query(x => x.EvaluatePartialExits(frame));
    public IReadOnlyList<HistoricalReplayAddOn> EvaluateAddOns(HistoricalReplayPortfolioFrame frame) => Query(x => x.EvaluateAddOns(frame));
    public IReadOnlyList<HistoricalReplayExitRequest> EvaluateExits(HistoricalReplayPortfolioFrame frame) => Query(x => x.EvaluateExits(frame));
    public bool ShouldExtendTarget(HistoricalReplayPortfolioFrame frame, HistoricalReplayOpenPosition position) => Query(x => x.ShouldExtendTarget(frame, position));
    public HistoricalReplayCandidate? AssessDeferredEntry(HistoricalReplayPortfolioFrame frame, HistoricalReplayCandidate pending,
        HistoricalReplayQuote optionQuote) => Query(x => x.AssessDeferredEntry(frame, pending, optionQuote));
}
