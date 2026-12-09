using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class TradingEngineEvidenceRecorder
{
    private readonly AsyncLocal<ReplayCycle?> replayCycle = new();
    private readonly Guid replayProcessInstanceId = Guid.NewGuid();

    public IDisposable BeginReplayCycle(string market, string engine, string kind,
        DateTimeOffset startedAtUtc, bool deferExecutionClocks = false)
    {
        var prior = replayCycle.Value;
        replayCycle.Value = new ReplayCycle(market, engine, kind, startedAtUtc) { DeferExecutionClocks = deferExecutionClocks };
        return new ReplayCycleScope(() => replayCycle.Value = prior);
    }

    private sealed class ReplayCycleScope(Action restore) : IDisposable
    {
        private bool disposed;
        public void Dispose() { if (!disposed) { disposed = true; restore(); } }
    }

    private sealed class ReplayCycle(string market, string engine, string kind, DateTimeOffset startedAtUtc)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Market { get; } = market;
        public string Engine { get; } = engine;
        public string Kind { get; } = kind;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public Dictionary<string, ReplayInputReference> Inputs { get; } = new(StringComparer.Ordinal);
        public List<string> Failures { get; } = [];
        public DateTimeOffset? PolicyAtUtc { get; set; }
        public Dictionary<string, string> QuoteSymbols { get; } = new(StringComparer.Ordinal);
        public bool DeferExecutionClocks { get; set; }
        public List<(string Kind, DateTimeOffset At, SensexFillSpotSample? Spot)> PendingExecutionClocks { get; } = [];
    }

    private void LinkReplayInput(string market, string engine, ReplayInputFrame frame)
    {
        var cycle = replayCycle.Value;
        if (cycle is null || cycle.Market != market || cycle.Engine != engine) return;
        cycle.Inputs[frame.Series] = new(frame.Series, frame.Epoch, frame.Sequence,
            frame.Hash, frame.Source, frame.ObservedAtUtc);
    }

    public async Task RecordReplayEventAsync(string market, string engine, string phase,
        string status, DateTimeOffset engineAtUtc, object safeEvidence, CancellationToken token)
    {
        var cycle = replayCycle.Value;
        if (cycle is null || cycle.Market != market || cycle.Engine != engine) return;
        try
        {
        if (phase == "CompletedCandles") cycle.PolicyAtUtc = engineAtUtc;
        var policyAt = phase == "PositionDecision" && market != "nifty" ? engineAtUtc : cycle.PolicyAtUtc ?? cycle.StartedAtUtc;
        var observation = new ReplayDecisionObservation(cycle.Id, market, engine, cycle.Kind,
            cycle.StartedAtUtc, clock.GetUtcNow(), engineAtUtc, phase, status,
            JsonSerializer.Serialize(safeEvidence), cycle.Inputs.Values.OrderBy(x => x.Series, StringComparer.Ordinal).ToArray(),
            cycle.Failures.ToArray()) { ProcessInstanceId = replayProcessInstanceId, PolicyAtUtc = policyAt };
        await RecordReplayInputAsync(market, engine, "decision-events", "System",
            [new ReplayInputValue("observation", JsonSerializer.Serialize(observation))], token,
            linkToCycle: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cycle.Failures.Add("decision-events: serialization failed.");
            LogReplayInputFailure(logger, market, phase, exception);
        }
    }

    public async Task RecordCurrentReplayExecutionClockAsync(string kind, DateTimeOffset at, CancellationToken token,
        SensexFillSpotSample? spot = null)
    {
        if (replayCycle.Value is not { } cycle) return;
        if (cycle.DeferExecutionClocks) { cycle.PendingExecutionClocks.Add((kind, at, spot)); return; }
        var series = kind == "Entry" ? "entry-option-quote" : "management-option-quote";
        await RecordCurrentReplaySnapshotAsync("execution-clock-" + kind, "SystemClock",
            new ReplayExecutionClock(kind, at, cycle.QuoteSymbols.GetValueOrDefault(series)) { SensexSpot = spot }, token);
        await RecordReplayEventAsync(cycle.Market, cycle.Engine, "ExecutionClock", kind, at, new { }, token);
    }

    public async Task FlushDeferredExecutionClocksAsync(CancellationToken token)
    {
        if (replayCycle.Value is not { } cycle) return;
        cycle.DeferExecutionClocks = false;
        foreach (var sample in cycle.PendingExecutionClocks)
            await RecordCurrentReplayExecutionClockAsync(sample.Kind, sample.At, token, sample.Spot);
        cycle.PendingExecutionClocks.Clear();
    }

    public void DeferCurrentExecutionClocks()
    {
        if (replayCycle.Value is { } cycle) cycle.DeferExecutionClocks = true;
    }
}
