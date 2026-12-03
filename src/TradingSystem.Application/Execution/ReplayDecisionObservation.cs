namespace TradingSystem.Application.Execution;

public sealed record ReplayInputReference(string Series, Guid Epoch, long Sequence,
    string Hash, string Source, DateTimeOffset ObservedAtUtc);

// Outcomes are audit references, never instructions for simulated entries/fills.
public sealed record ReplayDecisionObservation(Guid CycleId, string Market, string Engine,
    string CycleKind, DateTimeOffset CycleStartedAtUtc, DateTimeOffset ObservedAtUtc,
    DateTimeOffset EngineAtUtc, string Phase, string Status, string EvidenceJson,
    IReadOnlyList<ReplayInputReference> Inputs, IReadOnlyList<string> CaptureFailures)
{
    public Guid ProcessInstanceId { get; init; }
    public DateTimeOffset? PolicyAtUtc { get; init; }
}

public static class ReplayDecisionInputValidation
{
    public static IReadOnlyList<string> Validate(ReplayDecisionObservation observation,
        IReadOnlyDictionary<string, ReplayInputFrame> availableHeads)
    {
        var failures = new List<string>(observation.CaptureFailures);
        if (observation.CycleId == Guid.Empty || observation.CycleStartedAtUtc > observation.ObservedAtUtc)
            failures.Add("The evaluation cycle clock is invalid.");
        if (observation.PolicyAtUtc is { } policyAt && (policyAt < observation.CycleStartedAtUtc || policyAt > observation.ObservedAtUtc))
            failures.Add("The original policy clock is outside its captured phase.");
        foreach (var reference in observation.Inputs)
        {
            if (!availableHeads.TryGetValue(reference.Series, out var frame) ||
                frame.Epoch != reference.Epoch || frame.Sequence != reference.Sequence ||
                frame.Hash != reference.Hash || frame.Source != reference.Source ||
                frame.ObservedAtUtc != reference.ObservedAtUtc ||
                frame.Market != observation.Market || frame.Engine != observation.Engine)
                failures.Add(reference.Series + ": the exact observed input head is unavailable.");
            else if (frame.ObservedAtUtc > observation.ObservedAtUtc)
                failures.Add(reference.Series + ": input arrived after the recorded decision observation.");
        }
        if (observation.Inputs.Select(x => x.Series).Distinct(StringComparer.Ordinal).Count() != observation.Inputs.Count)
            failures.Add("The decision contains duplicate input-series references.");
        return failures;
    }
}
