using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class ReplayObservedInputReaderTests
{
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public void IntegrityOnlyAuditRetainsAllValidationWithoutPolicySnapshotReconstruction(string market)
    {
        var inputs=new ReplayInputTape();var events=new ReplayInputTape();
        var first=Input(inputs,market,0,100);var before=Decision(events,first,1);
        var revised=Input(inputs,market,2,102);var after=Decision(events,revised,3);
        ReplayInputFrame[][] cases=[[after,revised,before,first],[first,after],
            [first,before,revised with{Hash=new string('0',64)},after],
            [first,before,revised,after,first with{BuildVersion="wrong-build"}]];
        foreach(var frames in cases)
        {
            var read=ReplayObservedInputReader.Read(frames,_=>{});
            var audit=ReplayObservedInputReader.Audit(frames);
            Assert.Equal(read.VerifiedObservations,audit.VerifiedObservations);
            Assert.Equal(read.UnsupportedObservations,audit.UnsupportedObservations);
            Assert.Equal(read.SealedInputTails,audit.SealedInputTails);
            Assert.Equal(read.ObservedClockGaps,audit.ObservedClockGaps);
            Assert.Equal(read.Issues,audit.Issues);
        }
    }
    private static readonly DateTimeOffset At = new(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public void SealedRecordedEnginePausesCanBeAuditedWithoutCertifyingAlternativeStrategyCoverage(string market)
    {
        var open = new DateTimeOffset(2026, 12, 3, 3, 45, 0, TimeSpan.Zero);
        var tape = new ReplayInputTape();
        var frames = new List<ReplayInputFrame>();
        for (var minute = 0; minute <= 360; minute++)
        {
            var at = minute == 0 ? open.AddSeconds(-1) : minute == 360 ? open.AddMinutes(minute).AddSeconds(1) : open.AddMinutes(minute);
            var observation = new ReplayDecisionObservation(Guid.NewGuid(), market, "regular", "entry",
                at, at, at, "CycleCompleted", "Observed", "{}", [], []);
            var frame = tape.Prepare(market, "regular", "decision-events", "System", at,
                [new("observation", JsonSerializer.Serialize(observation))]);
            tape.Apply(frame); frames.Add(frame);
        }
        var all = frames.Append(Seal(frames[^1])).ToArray();
        var result = ReplayObservedInputReader.Audit(all);
        Assert.True(result.SealedRecordedInputsIntact);
        Assert.False(result.CompleteInputJournal);
        Assert.NotEmpty(result.ObservedClockGaps);
        Assert.Contains(result.Issues, x => x.Contains("decision-clock gap", StringComparison.Ordinal));
        Assert.Equal(0, result.UnsupportedObservations);
        Assert.False(ReplayObservedInputReader.Audit(all.Where((_, i) => i != 10).ToArray()).SealedRecordedInputsIntact);
        var prefix = ReplayObservedInputReader.Audit([.. frames.Take(3), Seal(frames[2])]);
        Assert.True(prefix.SealedRecordedInputsIntact);
        Assert.False(prefix.CompleteInputJournal); // Intact captured prefix is not a whole day.
        var corrupt = all.ToArray(); corrupt[10] = corrupt[10] with { Hash = new string('0', 64) };
        Assert.False(ReplayObservedInputReader.Audit(corrupt).SealedRecordedInputsIntact);
    }
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public void MidSessionAuditExposesEnginePausesWithoutWaitingForTheClosingSeal(string market)
    {
        var open=new DateTimeOffset(2026,12,3,3,45,0,TimeSpan.Zero);var tape=new ReplayInputTape();
        var frames=new List<ReplayInputFrame>();
        foreach(var span in new[]{(0,10),(25,30)})
        {
            var observation=new ReplayDecisionObservation(Guid.NewGuid(),market,"regular","entry",
                open.AddSeconds(span.Item1),open.AddSeconds(span.Item2),open.AddSeconds(span.Item1),"CycleCompleted","Observed","{}",[],[]);
            var frame=tape.Prepare(market,"regular","decision-events","System",observation.ObservedAtUtc,
                [new("observation",JsonSerializer.Serialize(observation))]);tape.Apply(frame);frames.Add(frame);
        }
        var result=ReplayObservedInputReader.Audit(frames);
        var gap=Assert.Single(result.ObservedClockGaps);
        Assert.Equal(open.AddSeconds(10),gap.FromUtc);Assert.Equal(open.AddSeconds(25),gap.ToUtc);
        Assert.Equal(0,result.UnsupportedObservations);Assert.False(result.CompleteInputJournal);
    }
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

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public void AfterHoursBuildMaySealOldInputHeadsButCannotWaiveMixedPolicyInputs(string market)
    {
        var input=Input(new(),market,0,100);var decision=Decision(new(),input,1);
        var baseline=ReplayObservedInputReader.Audit([input,decision,Seal(input,decision)]);
        static ReplayInputFrame DifferentBuild(ReplayInputFrame frame)
        {
            frame=frame with{BuildVersion="later-after-close-build",PolicyBuildId="later-policy-module",Hash=""};
            return frame with{Hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame))))};
        }
        var receipt=DifferentBuild(Seal(input,decision));
        var result=ReplayObservedInputReader.Audit([input,decision,receipt]);
        ReplayObservedInputReader.RequirePolicyBuild([input,decision,receipt],input.PolicyBuildId!);
        Assert.Throws<InvalidDataException>(()=>ReplayObservedInputReader.RequirePolicyBuild([receipt],input.PolicyBuildId!));
        Assert.True(result.SealedInputTails);
        Assert.Equal(baseline.Issues,result.Issues);
        Assert.Equal(baseline.VerifiedObservations,result.VerifiedObservations);
        var changedInput=DifferentBuild(new ReplayInputTape().Prepare(market,"regular","other-policy-input","Groww",At,
            [new("value","1")]));
        var mixed=ReplayObservedInputReader.Audit([input,decision,changedInput,receipt]);
        Assert.Throws<InvalidDataException>(()=>ReplayObservedInputReader.RequirePolicyBuild([input,decision,changedInput,receipt],input.PolicyBuildId!));
        Assert.Contains(mixed.Issues,x=>x.Contains("different application builds",StringComparison.Ordinal));
        var corrupt=ReplayObservedInputReader.Audit([input,decision,receipt with{Hash=new string('0',64)}]);
        Assert.False(corrupt.SealedInputTails);
        Assert.Contains(corrupt.Issues,x=>x.Contains("checksum",StringComparison.Ordinal));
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
        Assert.False(result.SealedRecordedInputsIntact);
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
