using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class ReplayObservedInputReaderTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
    private static ReplayInputFrame Input(ReplayInputTape tape, string market, int seconds, int close)
    {
        var frame = tape.Prepare(market, "regular", "spot", "Groww", At.AddSeconds(seconds),
            [new("candle", JsonSerializer.Serialize(new { close }))]);
        tape.Apply(frame);
        return frame;
    }
    private static ReplayInputFrame Decision(ReplayInputTape tape, ReplayInputFrame input, int seconds)
    {
        var at = At.AddSeconds(seconds);
        var observation = new ReplayDecisionObservation(Guid.NewGuid(), input.Market, "regular", "entry",
            At, at, At, "EntryDecision", "Independent policy comparison", "{}",
            [new(input.Series, input.Epoch, input.Sequence, input.Hash, input.Source, input.ObservedAtUtc)], []);
        var frame = tape.Prepare(input.Market, "regular", "decision-events", "System", at,
            [new("observation", JsonSerializer.Serialize(observation))]);
        tape.Apply(frame);
        return frame;
    }

    [Fact]
    public void DecisionReadsExactOlderRevisionEvenWhenFinalRevisionAlreadyExists()
    {
        var inputs = new ReplayInputTape(); var events = new ReplayInputTape();
        var first = Input(inputs, "nifty", 0, 100);
        var before = Decision(events, first, 1);
        var revised = Input(inputs, "nifty", 2, 102);
        var after = Decision(events, revised, 3);
        var observed = new List<int>();
        var result = ReplayObservedInputReader.Read([after, revised, before, first], resolved =>
            observed.Add(JsonDocument.Parse(resolved.Inputs["spot"].Single().Json).RootElement.GetProperty("close").GetInt32()));
        Assert.Equal([100, 102], observed);
        Assert.Equal(2, result.VerifiedObservations);
        Assert.Equal(0, result.UnsupportedObservations);
    }

    [Fact]
    public void OneMarketsMissingInputDoesNotInvalidateAnotherMarket()
    {
        var n = Input(new(), "nifty", 0, 100);
        var s = Input(new(), "sensex", 0, 200);
        var nDecision = Decision(new(), n, 1);
        var sDecision = Decision(new(), s, 1);
        var markets = new List<string>();
        var result = ReplayObservedInputReader.Read([nDecision, s, sDecision], x => markets.Add(x.Observation.Market));
        Assert.Equal(["sensex"], markets);
        Assert.Equal(1, result.UnsupportedObservations);
        Assert.Equal(1, result.VerifiedObservations);
    }

    [Fact]
    public void MissingMiddleFrameRejectsDependentDecisionInsteadOfUsingFinalState()
    {
        var inputs = new ReplayInputTape();
        var first = Input(inputs, "bank-nifty", 0, 100);
        Input(inputs, "bank-nifty", 1, 101);
        var third = Input(inputs, "bank-nifty", 2, 102);
        var decision = Decision(new(), third, 3);
        var result = ReplayObservedInputReader.Read([first, third, decision], _ => Assert.Fail("Unverified input was evaluated."));
        Assert.Equal(0, result.VerifiedObservations);
        Assert.Equal(1, result.UnsupportedObservations);
    }

    [Fact]
    public void FutureInputCannotLeakIntoEarlierDecision()
    {
        var input = Input(new(), "nifty", 10, 100);
        var decision = Decision(new(), input, 1);
        var result = ReplayObservedInputReader.Read([input, decision], _ => Assert.Fail("Future input leaked."));
        Assert.Equal(1, result.UnsupportedObservations);
    }

    private static ReplayInputFrame Seal(params ReplayInputFrame[] heads)
    {
        var at = new DateTimeOffset(2026, 12, 3, 10, 10, 0, TimeSpan.Zero);
        var seal = new ReplayInputSessionSeal(new(2026, 12, 3), heads[0].Market, "regular", at,
            heads.Select(x => new ReplayInputReference(x.Series, x.Epoch, x.Sequence, x.Hash, x.Source, x.ObservedAtUtc)).ToArray());
        return new ReplayInputTape().Prepare(heads[0].Market, "regular", "session-seal", "System", at,
            [new("seal", JsonSerializer.Serialize(seal))]);
    }

    [Fact]
    public void SealedShortSampleIsNotCertifiedAsAFullDay()
    {
        var input = Input(new(), "nifty", 0, 100);
        var decision = Decision(new(), input, 1);
        var result = ReplayObservedInputReader.Read([input, decision, Seal(input, decision)], _ => { });
        Assert.True(result.SealedInputTails);
        Assert.False(result.CompleteInputJournal);
        Assert.Contains(result.Issues, x => x.Contains("decision clock", StringComparison.Ordinal));
    }

    [Fact]
    public void SealedManagementOnlyStreamCannotCertifyTheRegularSession()
    {
        var observation = new ReplayDecisionObservation(Guid.NewGuid(), "nifty", "positions", "management",
            At, At, At, "CycleCompleted", "Observed", "{}", [], []);
        var decision = new ReplayInputTape().Prepare("nifty", "positions", "decision-events", "System", At,
            [new("observation", JsonSerializer.Serialize(observation))]);
        var close = At.AddHours(7);
        var seal = new ReplayInputSessionSeal(new(2026, 12, 3), "nifty", "positions", close,
            [new(decision.Series, decision.Epoch, decision.Sequence, decision.Hash, decision.Source, decision.ObservedAtUtc)]);
        var frame = new ReplayInputTape().Prepare("nifty", "positions", "session-seal", "System", close,
            [new("seal", JsonSerializer.Serialize(seal))]);
        var result = ReplayObservedInputReader.Read([decision, frame], _ => { });
        Assert.True(result.SealedInputTails);
        Assert.False(result.CompleteInputJournal);
        Assert.Contains(result.Issues, x => x.Contains("regular decision clock is absent", StringComparison.Ordinal));
    }

    [Fact]
    public void TruncatedTailDoesNotDiscardAnEarlierUsableDecision()
    {
        var tape = new ReplayInputTape();
        var first = Input(tape, "nifty", 0, 100);
        var decision = Decision(new(), first, 1);
        var tail = Input(tape, "nifty", 2, 102);
        var result = ReplayObservedInputReader.Read([first, decision, Seal(tail, decision)], _ => { });
        Assert.Equal(1, result.VerifiedObservations);
        Assert.False(result.SealedInputTails);
        Assert.False(result.CompleteInputJournal);
    }

    [Fact]
    public void ByteIdenticalArchiveBatchRetryIsIdempotent()
    {
        var input = Input(new(), "sensex", 0, 100);
        var decision = Decision(new(), input, 1);
        var result = ReplayObservedInputReader.Read([input, decision, input, decision], _ => { });
        Assert.Equal(1, result.VerifiedObservations);
        Assert.Equal(0, result.UnsupportedObservations);
    }
}
