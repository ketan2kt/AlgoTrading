using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class ObservedOriginalPolicyScopeTests
{
    private static readonly DateOnly Date = new(2026, 12, 4);
    private static readonly DateTimeOffset Open = new(2026, 12, 4, 3, 45, 0, TimeSpan.Zero);
    private static readonly string[] Markets = ["NIFTY", "SENSEX", "BANKNIFTY"];

    [Fact]
    public void IntactOriginalInputJournalsAreNotRejectedByAnInterruptedRecorderBadge()
    {
        var sessions = Markets.Select(Capture).ToArray();
        var execution = SessionPolicyReceipt.ComparisonExecution with { EntrySlippagePercent = 0, ExitSlippagePercent = 0,
            ObservedPaperExecution = true, RequireDisplayedFillSize = false };
        var regular = HistoricalSharedPortfolioComparison.RunEligible(sessions, Markets, (_, _) => new Quiet(), (_, _) => new Quiet(), execution, execution);
        Assert.Empty(regular.Days); // Generic strategy coverage is still mandatory.
        var scoped = HistoricalSharedPortfolioComparison.RunObservedOriginalPolicy(sessions, (_, _) => new Quiet(), (_, _) => new Quiet(), execution);
        Assert.Single(scoped.Days);
        Assert.All(sessions, x => Assert.False(x.EligibleOptionUniverseComplete));
        Assert.Contains(scoped.EvidenceGaps, x => x.Contains("no general candidate-universe", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => HistoricalSharedPortfolioComparison.RunObservedOriginalPolicy(sessions,
            (_, _) => new Quiet(), (_, _) => new Quiet("different-code"), execution));
        Assert.Throws<InvalidDataException>(() => HistoricalSharedPortfolioComparison.RunObservedOriginalPolicy(sessions[..2],
            (_, _) => new Quiet(), (_, _) => new Quiet(), execution));
    }

    private static HistoricalReplaySessionData Capture(string symbol)
    {
        var market = symbol switch { "NIFTY" => "nifty", "SENSEX" => "sensex", _ => "bank-nifty" };
        var tape = new ReplayInputTape(); var frames = new List<ReplayInputFrame>();
        for (var seconds = 0; seconds <= 6 * 60 * 60; seconds += 5)
        {
            var at = Open.AddSeconds(seconds);
            var observation = new ReplayDecisionObservation(Guid.NewGuid(), market, "regular", "scope-test", at, at, at,
                "CycleCompleted", "Observed", "{}", [], []);
            var frame = tape.Prepare(market, "regular", "decision-events", "System", at,
                [new("observation", JsonSerializer.Serialize(observation))]);
            tape.Apply(frame); frames.Add(frame);
        }
        var head = tape.Head!; var sealAt = Open.AddMinutes(385);
        var seal = new ReplayInputSessionSeal(Date, market, "regular", sealAt,
            [new(head.Series, head.Epoch, head.Sequence, head.Hash, head.Source, head.ObservedAtUtc)]);
        frames.Add(new ReplayInputTape().Prepare(market, "regular", "session-seal", "System", sealAt,
            [new("seal", JsonSerializer.Serialize(seal))]));
        return new(Date, symbol, [], [], Open, Open.AddMinutes(375))
        { ObservedInputFrames = frames, PolicyInputManifest = "Original-policy scope fixture; not a real market session",
            UnsupportedContractCoverage = ["Recorder transport interruption"] };
    }

    private sealed class Quiet(string version = "same-original-policy") : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => version;
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) => [];
    }
}
