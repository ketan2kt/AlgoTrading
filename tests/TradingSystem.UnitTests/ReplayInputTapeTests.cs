using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class ReplayInputTapeTests
{
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public void FastUnchangedCheckCannotHideRevisionsRemovalDuplicatesOrProviderChanges(string market)
    {
        var tape = new ReplayInputTape();
        ReplayInputValue[] inputs = [Value("a", 100), Value("b", 101)];
        Assert.False(tape.HasSameInputState("Groww", inputs));
        var frame = tape.Prepare(market, "regular", "spot", "Groww", At, inputs);
        tape.Apply(frame);
        Assert.True(tape.HasSameInputState("Groww", [inputs[1], inputs[0]]));
        Assert.False(tape.HasSameInputState("Upstox", inputs));
        Assert.False(tape.HasSameInputState("Groww", [inputs[0]]));
        Assert.False(tape.HasSameInputState("Groww", [inputs[0], inputs[0]]));
        Assert.False(tape.HasSameInputState("Groww", [inputs[0], Value("b", 102)]));
        Assert.False(tape.HasSameInputState("Groww", [inputs[0], Value("c", 101)]));
        Assert.Same(frame, tape.Head);
        var heartbeat = tape.Prepare(market, "regular", "spot", "Groww", At.AddMinutes(1), inputs);
        Assert.Empty(heartbeat.Upserts);
        Assert.Equal(frame.StateHash, heartbeat.StateHash);
        tape.Apply(heartbeat);
        Assert.Equal(2, tape.Head!.Sequence);
    }

    private static readonly DateTimeOffset At = new(2026, 12, 3, 4, 38, 0, TimeSpan.Zero);
    private static ReplayInputValue Value(string key, decimal close) => new(key, JsonSerializer.Serialize(new { close }));
    private static ReplayInputFrame Capture(ReplayInputTape tape, int seconds, params ReplayInputValue[] values)
    {
        var frame = tape.Prepare("nifty", "regular", "spot", "Groww", At.AddSeconds(seconds), values);
        tape.Apply(frame);
        return frame;
    }

    [Fact]
    public void OriginalRevisionSurvivesALaterRevisionOfTheSameCandle()
    {
        var capture = new ReplayInputTape();
        var first = Capture(capture, 0, Value("09:07", 100));
        var revised = Capture(capture, 20, Value("09:07", 102));
        var replay = new ReplayInputTape();
        replay.Apply(first);
        Assert.Equal(100, JsonDocument.Parse(replay.Snapshot.Single().Json).RootElement.GetProperty("close").GetDecimal());
        replay.Apply(revised);
        Assert.Equal(102, JsonDocument.Parse(replay.Snapshot.Single().Json).RootElement.GetProperty("close").GetDecimal());
        Assert.Single(revised.Upserts);
    }

    [Fact]
    public void UnchangedPollKeepsItsClockWithoutCopyingHistory()
    {
        var tape = new ReplayInputTape();
        Capture(tape, 0, Value("a", 100));
        var again = Capture(tape, 4, Value("a", 100));
        Assert.Empty(again.Upserts);
        Assert.Empty(again.Removed);
        Assert.Equal(At.AddSeconds(4), again.ObservedAtUtc);
        Assert.Equal(2, again.Sequence);
    }

    [Fact]
    public void ProviderSwitchAndRemovedRowsReconstructExactObservation()
    {
        var tape = new ReplayInputTape();
        var first = Capture(tape, 0, Value("Groww:a", 100), Value("Groww:b", 101));
        var switched = tape.Prepare("nifty", "regular", "spot", "Upstox", At.AddSeconds(4), [Value("Upstox:a", 99)]);
        tape.Apply(switched);
        var replay = new ReplayInputTape();
        replay.Apply(first);
        replay.Apply(switched);
        Assert.Equal("Upstox", switched.Source);
        Assert.Equal(2, switched.Removed.Count);
        Assert.Equal("Upstox:a", replay.Snapshot.Single().Key);
    }

    [Fact]
    public void MissingFrameDoesNotSilentlyBecomeVerifiedHistory()
    {
        var tape = new ReplayInputTape();
        var first = Capture(tape, 0, Value("a", 1));
        Capture(tape, 1, Value("a", 2));
        var third = Capture(tape, 2, Value("a", 3));
        var replay = new ReplayInputTape();
        replay.Apply(first);
        Assert.Throws<InvalidDataException>(() => replay.Apply(third));
    }

    [Fact]
    public void AlteredPayloadIsRejectedWithoutMutatingReaderState()
    {
        var tape = new ReplayInputTape();
        var first = Capture(tape, 0, Value("a", 1));
        var second = Capture(tape, 1, Value("a", 2));
        var replay = new ReplayInputTape();
        replay.Apply(first);
        Assert.Throws<InvalidDataException>(() => replay.Apply(second with { Upserts = [Value("a", 999)] }));
        replay.Apply(second);
        Assert.Equal(tape.Snapshot, replay.Snapshot);
    }

    [Fact]
    public void FailedAppendCanRetryWithoutAdvancingSequence()
    {
        var tape = new ReplayInputTape();
        var failed = tape.Prepare("nifty", "regular", "spot", "Groww", At, [Value("a", 1)]);
        var retry = tape.Prepare("nifty", "regular", "spot", "Groww", At.AddSeconds(1), [Value("a", 2)]);
        Assert.Equal(1, failed.Sequence);
        Assert.Equal(1, retry.Sequence);
        tape.Apply(retry);
    }

    [Fact]
    public void RestartCheckpointIsExplicitAndCannotSpliceIntoExistingEpoch()
    {
        var tape = new ReplayInputTape();
        Capture(tape, 0, Value("a", 1));
        var restarted = Capture(new ReplayInputTape(), 4, Value("a", 2));
        Assert.True(restarted.Checkpoint);
        Assert.Throws<InvalidDataException>(() => tape.Apply(restarted));
        var reader = new ReplayInputTape();
        reader.Apply(restarted);
        Assert.Single(reader.Snapshot);
    }

    [Fact]
    public void DuplicateKeysAndBackwardClocksAreRejected()
    {
        var tape = new ReplayInputTape();
        Assert.Throws<InvalidDataException>(() => Capture(tape, 0, Value("a", 1), Value("a", 2)));
        Capture(tape, 10, Value("a", 1));
        Assert.Throws<InvalidDataException>(() => Capture(tape, 9, Value("a", 2)));
    }

    [Fact]
    public void MarketsDoNotShareFramesEvenWithIdenticalPrices()
    {
        var tape = new ReplayInputTape();
        Capture(tape, 0, Value("a", 1));
        Assert.Throws<InvalidDataException>(() => tape.Prepare("sensex", "regular", "spot", "Groww", At.AddSeconds(1), [Value("a", 1)]));
    }

    [Fact]
    public void SerializedFramesRoundTripWithoutLosingIntegrityOrDecimalPrecision()
    {
        var tape = new ReplayInputTape();
        var first = Capture(tape, 0, Value("a", 25613.6500m));
        var serialized = JsonSerializer.Serialize(first);
        var reader = new ReplayInputTape();
        reader.Apply(JsonSerializer.Deserialize<ReplayInputFrame>(serialized)!);
        Assert.Equal(tape.Snapshot, reader.Snapshot);
    }

    [Fact]
    public void OneRevisionDoesNotCopyAnEntireSession()
    {
        var tape = new ReplayInputTape();
        var history = Enumerable.Range(0, 375).Select(i => Value("bar-" + i, i + 100m)).ToArray();
        var first = Capture(tape, 0, history);
        history[^1] = Value("bar-374", 475);
        var changed = Capture(tape, 4, history);
        Assert.Single(changed.Upserts);
        Assert.True(JsonSerializer.Serialize(changed).Length * 10 < JsonSerializer.Serialize(first).Length);
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public void EachMarketRetainsItsOwnBuildAndProviderClock(string market)
    {
        var tape = new ReplayInputTape();
        var frame = tape.Prepare(market, "regular", "spot", "Groww", At, [Value("a", 1)]);
        tape.Apply(frame);
        Assert.False(string.IsNullOrWhiteSpace(frame.BuildVersion));
        var switched = tape.Prepare(market, "regular", "spot", "Upstox", At.AddSeconds(4), [Value("a", 1)]);
        tape.Apply(switched);
        Assert.Equal(frame.BuildVersion, switched.BuildVersion);
        Assert.Equal(frame.Hash, switched.PreviousHash);
        Assert.Equal(market, switched.Market);
        Assert.Empty(switched.Upserts);
    }

    [Fact]
    public void NextSessionCannotContinueAnOldSessionEpoch()
    {
        var tape = new ReplayInputTape();
        Capture(tape, 0, Value("a", 1));
        Assert.Throws<InvalidDataException>(() => tape.Prepare("nifty", "regular", "spot", "Groww",
            At.AddDays(1), [Value("a", 2)]));
    }
}
