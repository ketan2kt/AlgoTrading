using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class HistoricalObservedInputTimelineTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 4, 3, 45, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("nifty", "NIFTY")]
    [InlineData("sensex", "SENSEX")]
    [InlineData("bank-nifty", "BANKNIFTY")]
    public void InputRevisionsAndProviderIdentitySurviveWithoutUsingDecisionOutcomes(string market, string symbol)
    {
        var inputTape = new ReplayInputTape(); var decisionTape = new ReplayInputTape();
        var first = Candle(inputTape, market, 65, 100, "Groww");
        var before = Decision(decisionTape, market, 67, Guid.NewGuid(), first, "Rejected");
        var revised = Candle(inputTape, market, 75, 103, "Upstox");
        var after = Decision(decisionTape, market, 77, Guid.NewGuid(), revised, "Accepted");
        var timeline = HistoricalObservedInputTimeline.Build([after, revised, before, first], symbol, null);
        Assert.Equal(2, timeline.Evaluations.Count);
        Assert.Equal(100, Assert.Single(timeline.Evaluations[0].CompletedBars).Close);
        Assert.Equal("Groww", timeline.Evaluations[0].CompletedBars[0].Source);
        Assert.Equal(103, Assert.Single(timeline.Evaluations[1].CompletedBars).Close);
        Assert.Equal("Upstox", timeline.Evaluations[1].CompletedBars[0].Source);
        Assert.Equal(0, timeline.Integrity.UnsupportedObservations);
        Assert.False(timeline.Integrity.CompleteInputJournal); // short samples never certify a full session
    }

    [Fact]
    public void MultiplePositionQuotesInOneCycleAreNotDiscardedByTheLastObservation()
    {
        var input = new ReplayInputTape(); var events = new ReplayInputTape(); var cycle = Guid.NewGuid();
        ReplayInputFrame Quote(int seconds, string symbol)
        {
            var frame = input.Prepare("nifty", "regular", "management-option-quote", "Groww", At.AddSeconds(seconds),
                [new("snapshot", JsonSerializer.Serialize(new { TradingSymbol = symbol,
                    quote = new GrowwQuote(100, null, 99, 10, 101, 10, null, null, null) }))]);
            input.Apply(frame); return frame;
        }
        var first = Quote(65, "NIFTY100CE");
        var a = Decision(events, "nifty", 66, cycle, first, "Hold", "PositionDecision");
        var second = Quote(67, "NIFTY100PE");
        var b = Decision(events, "nifty", 68, cycle, second, "Hold", "PositionDecision");
        var timeline = HistoricalObservedInputTimeline.Build([first, a, second, b], "NIFTY", null);
        Assert.Equal(2, timeline.Evaluations.Count);
        Assert.Equal("NIFTY100CE", Assert.Single(timeline.Evaluations[0].ManagedSymbols!));
        Assert.Equal("NIFTY100PE", Assert.Single(timeline.Evaluations[1].ManagedSymbols!));
        Assert.All(timeline.Evaluations, x => Assert.False(x.EvaluateEntry));
        Assert.Equal(2, timeline.Quotes.Count);
    }

    [Fact]
    public void UnchangedPollsShareTheirNativeArrayAndMissingReferencesDoNotFallBack()
    {
        var input = Candle(new(), "nifty", 65, 100, "Groww"); var events = new ReplayInputTape();
        var a = Decision(events, "nifty", 66, Guid.NewGuid(), input, "NoSignal");
        var b = Decision(events, "nifty", 67, Guid.NewGuid(), input, "NoSignal");
        var timeline = HistoricalObservedInputTimeline.Build([input, a, b], "NIFTY", null);
        Assert.Same(timeline.Evaluations[0].CompletedBars, timeline.Evaluations[1].CompletedBars);
        Assert.Throws<InvalidDataException>(() => HistoricalObservedInputTimeline.Build([a, b], "NIFTY", null));
    }

    private static ReplayInputFrame Candle(ReplayInputTape tape, string market, int seconds, decimal close, string source)
    {
        var frame = tape.Prepare(market, "regular", "spot-session", source, At.AddSeconds(seconds),
            [new("candle", JsonSerializer.Serialize(new { Source = source, OpenTimeUtc = At, IntervalSeconds = 60,
                Open = close, High = close + 1, Low = close - 1, Close = close, Volume = 100L, IsValid = true }))]);
        tape.Apply(frame); return frame;
    }

    [Fact]
    public void AnExplicitEmptyReadCannotBeReplacedWithNativeHistory()
    {
        var tape = new ReplayInputTape(); var events = new ReplayInputTape();
        var full = Candle(tape, "nifty", 65, 100, "Groww");
        var native = new ReplayInputTape().Prepare("nifty", "market-data", "native/index/Groww", "Groww", At.AddSeconds(65),
            [new("candle", JsonSerializer.Serialize(new { Symbol = "NIFTY", Source = "Groww", OpenTimeUtc = At,
                IntervalSeconds = 60, Open = 100, High = 101, Low = 99, Close = 100, Volume = 100L, IsValid = true }))]);
        var first = Decision(events, "nifty", 66, Guid.NewGuid(), full, "Rejected");
        var empty = tape.Prepare("nifty", "regular", "spot-session", "Groww", At.AddSeconds(67), []);
        tape.Apply(empty);
        var second = Decision(events, "nifty", 68, Guid.NewGuid(), empty, "WarmingUp");
        var timeline = HistoricalObservedInputTimeline.Build([native, full, first, empty, second], "NIFTY", null);
        Assert.Single(timeline.Evaluations[0].CompletedBars);
        Assert.Empty(timeline.Evaluations[1].CompletedBars);
        Assert.Empty(timeline.Evaluations[1].ExactInputBars["spot-session"]);
    }

    [Fact]
    public void PositionDecisionKeepsItsOwnRevisionInsteadOfTheLaterCycleSnapshot()
    {
        var inputs = new ReplayInputTape(); var events = new ReplayInputTape(); var cycle = Guid.NewGuid();
        var first = Candle(inputs, "nifty", 65, 100, "Groww");
        var early = Decision(events, "nifty", 66, cycle, first, "Hold", "PositionDecision");
        var revised = Candle(inputs, "nifty", 67, 103, "Groww");
        var late = Decision(events, "nifty", 68, cycle, revised, "Completed", "CycleCompleted");
        var timeline = HistoricalObservedInputTimeline.Build([first, early, revised, late], "NIFTY", null);
        Assert.Equal(2, timeline.Evaluations.Count);
        Assert.Equal(100, Assert.Single(timeline.Evaluations[0].CompletedBars).Close);
        Assert.Equal(103, Assert.Single(timeline.Evaluations[1].CompletedBars).Close);
        Assert.False(timeline.Evaluations[0].EvaluateEntry);
    }

    private static ReplayInputFrame Decision(ReplayInputTape tape, string market, int seconds, Guid cycle,
        ReplayInputFrame input, string status, string phase = "EntryDecision")
    {
        var time = At.AddSeconds(seconds);
        var observation = new ReplayDecisionObservation(cycle, market, "regular", "evaluation", At.AddSeconds(64),
            time, time, phase, status, "{\"quantity\":999999,\"pnl\":999999}",
            [new(input.Series, input.Epoch, input.Sequence, input.Hash, input.Source, input.ObservedAtUtc)], []);
        var frame = tape.Prepare(market, "regular", "decision-events", "System", time,
            [new("observation", JsonSerializer.Serialize(observation))]);
        tape.Apply(frame); return frame;
    }
}
