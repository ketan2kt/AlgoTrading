namespace TradingSystem.Application.Execution;

// An independently evaluated original policy, not the accepted trade ledger,
// identifies the first economically actionable entry-path divergence. Alternate
// quotes cannot manufacture unrelated earlier trades in the comparison baseline.
public sealed class HistoricalEntryComparisonPolicy(string market,
    IHistoricalReplayPortfolioPolicy original, IHistoricalReplayPortfolioPolicy revised,
    Action<DateTimeOffset, string, IReadOnlyList<HistoricalReplayCandidate>, IReadOnlyList<HistoricalReplayCandidate>>? changed = null,
    Action<HistoricalReplayPortfolioFrame, HistoricalReplayCandidate, bool, bool>? admissionChanged = null)
    : IHistoricalReplayPortfolioPolicy
{
    public bool Diverged { get; private set; }
    private readonly Dictionary<string, HistoricalReplayCandidate> originalRequests = new(StringComparer.Ordinal);
    public string CodeVersion => revised.CodeVersion;
    public string ConfigurationManifest => revised.ConfigurationManifest;
    public bool ProductionPolicyParityVerified => original.ProductionPolicyParityVerified && revised.ProductionPolicyParityVerified;
    public string? ObservedInputClockVersion => revised.ObservedInputClockVersion;

    public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame)
    {
        if (Diverged) return revised.Evaluate(frame);
        var before = original.Evaluate(frame);
        var after = revised.Evaluate(frame);
        foreach (var request in before) originalRequests[request.Symbol] = request;
        // Opportunity metadata describes an otherwise identical request. It is
        // enforced by deferred admission, not permission to switch quote paths.
        // Comparing record identity here would unlock alternate quotes before
        // the original request's captured admission had actually succeeded.
        var beforeRequests = before.Select(RequestIdentity).ToArray();
        var afterRequests = after.Select(RequestIdentity).ToArray();
        var removed = beforeRequests.Except(afterRequests).ToArray();
        var introduced = afterRequests.Except(beforeRequests).ToArray();
        // A rejected original request with no submission clock never became a
        // trade in either path. It must not unlock arbitrary alternate entries.
        if (introduced.Length > 0 || removed.Any(x => frame.Market.ObservedEvaluation?.ExecutionAt(market, x.Symbol, "Entry") is not null))
        {
            Diverged = true;
            changed?.Invoke(frame.Market.AvailableAtUtc, market, before, after);
        }
        return after;
    }

    private static HistoricalReplayCandidate RequestIdentity(HistoricalReplayCandidate candidate) =>
        candidate with { EntryOpportunity = null, SensexResumptionBreak = null };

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
        HistoricalReplayQuote optionQuote)
    {
        if (Diverged) return revised.AssessDeferredEntry(frame, pending, optionQuote);
        originalRequests.TryGetValue(pending.Symbol, out var originalRequest);
        var before = original.AssessDeferredEntry(frame, pending with
        {
            EntryOpportunity = originalRequest?.EntryOpportunity,
            SensexResumptionBreak = originalRequest?.SensexResumptionBreak
        }, optionQuote);
        var after = revised.AssessDeferredEntry(frame, pending, optionQuote);
        // Metadata alone is not divergence, but its execution gate can genuinely
        // change admission. Record that decision before subsequent replacements
        // are simulated; do not keep anchoring a now-different portfolio.
        if ((before is null ? null : RequestIdentity(before)) !=
            (after is null ? null : RequestIdentity(after)))
        {
            Diverged = true;
            changed?.Invoke(frame.Market.AvailableAtUtc, market,
                before is null ? [] : [before], after is null ? [] : [after]);
            admissionChanged?.Invoke(frame, pending, before is not null, after is not null);
        }
        return after;
    }
}
