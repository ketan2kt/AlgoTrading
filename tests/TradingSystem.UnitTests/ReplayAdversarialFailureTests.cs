using System.Reflection;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;

namespace TradingSystem.UnitTests;

public sealed class ReplayAdversarialFailureTests
{
    private static readonly DateTimeOffset Open = new(2026, 12, 4, 3, 45, 0, TimeSpan.Zero);
    private static readonly HistoricalReplayParameters Paper = SessionPolicyReceipt.ComparisonExecution with
    { ObservedPaperExecution = true, RequireDisplayedFillSize = false, EntrySlippagePercent = 0, ExitSlippagePercent = 0 };
    private static string Code(string index) => index switch { "NIFTY" => "nifty", "SENSEX" => "sensex", _ => "bank-nifty" };
    private static ReplayInputReference Ref(ReplayInputFrame frame) => new(frame.Series, frame.Epoch, frame.Sequence, frame.Hash, frame.Source, frame.ObservedAtUtc);

    [Theory]
    [InlineData("NIFTY")]
    [InlineData("SENSEX")]
    [InlineData("BANKNIFTY")]
    public void EntryAndManagementVersionsCannotOverwriteEachOther(string index)
    {
        ReplayInputFrame Candle(string series, int second, int price) => new ReplayInputTape().Prepare(Code(index), "regular", series,
            "Groww", Open.AddSeconds(second), [new("c", JsonSerializer.Serialize(new { Source = "Groww", OpenTimeUtc = Open.AddMinutes(-1),
                IntervalSeconds = 60, Open = price, High = price + 1, Low = price - 1, Close = price, Volume = 100L, IsValid = true }))]);
        var entry = Candle("spot-session", 2, 103);
        var invalidation = Candle("invalidation-candles", 1, 100);
        var failed = Candle("failed-setup-candles", 1, 99);
        var continuation = Candle("continuation-candles", 1, 98);
        var at = Open.AddSeconds(3);
        var observation = new ReplayDecisionObservation(Guid.NewGuid(), Code(index), "regular", "entry", Open, at, Open,
            "EntryDecision", "Observed", "{}", [Ref(entry), Ref(invalidation), Ref(failed), Ref(continuation)], []) { PolicyAtUtc = Open };
        var decision = new ReplayInputTape().Prepare(Code(index), "regular", "decision-events", "System", at,
            [new("observation", JsonSerializer.Serialize(observation))]);
        var timeline = HistoricalObservedInputTimeline.Build([entry, invalidation, failed, continuation, decision], index, null);
        var evaluated = Assert.Single(timeline.Evaluations);
        Assert.Equal(103, Assert.Single(evaluated.CompletedBars).Close);
        Assert.Equal(100, Assert.Single(evaluated.ExactInputBars["invalidation-candles"]).Close);
        Assert.Equal(99, Assert.Single(evaluated.ExactInputBars["failed-setup-candles"]).Close);
        Assert.Equal(98, Assert.Single(evaluated.ExactInputBars["continuation-candles"]).Close);
    }

    [Theory]
    [InlineData("NIFTY")]
    [InlineData("SENSEX")]
    [InlineData("BANKNIFTY")]
    public void DelayedJournalCrossingCutoffPreservesDecisionFillsAndCosts(string index)
    {
        var symbol = index + "100CE";
        var policyAt = Open.AddMinutes(344).AddSeconds(59); // 14:59:59 IST
        var entryAt = policyAt.AddMilliseconds(900);
        var exitAt = policyAt.AddSeconds(3);
        var buy = new HistoricalReplayQuote(symbol, policyAt.AddMilliseconds(500), 99) { BidPrice = 98, OfferPrice = 100 };
        var sell = new HistoricalReplayQuote(symbol, exitAt.AddMilliseconds(-100), 90) { BidPrice = 88, OfferPrice = 91 };
        HistoricalObservedEvaluation[] Ticks(bool delayed) =>
        [new(delayed ? policyAt.AddSeconds(2) : entryAt, policyAt, index, "regular", [])
            { PolicyAtUtc = policyAt, RequireExecutionClocks = true, EntryQuoteSymbols = [symbol], ObservedQuotes = [buy],
                ExecutionClocks = [new("Entry", entryAt, symbol)] },
         new(delayed ? exitAt.AddSeconds(1) : exitAt, exitAt, index, "positions", [])
            { PolicyAtUtc = exitAt, RequireExecutionClocks = true, EvaluateEntry = false, ManagedSymbols = [symbol], ObservedQuotes = [sell],
                ExecutionClocks = [new("Management", exitAt, symbol)] }];
        HistoricalReplayResult Run(bool delayed) => HistoricalPortfolioReplay.Run([], [],
            new HistoricalMultiMarketPortfolioPolicy(new Dictionary<string, IHistoricalReplayPortfolioPolicy> { [index] = new WindowPolicy(symbol) }),
            Paper, Open, Open.AddMinutes(375), observedEvaluations: Ticks(delayed));
        var direct = Run(false); var delayed = Run(true);
        var fill = Assert.Single(delayed.Trades);
        Assert.Equal(entryAt, fill.EntryAtUtc);
        Assert.Equal(exitAt, fill.ExitAtUtc);
        Assert.Equal(Assert.Single(direct.Trades), fill);
        Assert.Equal(direct.NetPnl, delayed.NetPnl);
        Assert.Equal(fill.GrossPnl - fill.Costs, fill.NetPnl);
        Assert.True(fill.Costs > 0);
    }

    [Theory]
    [InlineData("NIFTY")]
    [InlineData("SENSEX")]
    [InlineData("BANKNIFTY")]
    public void ExecutionClocksCannotPrecedeTheirInputsOrFollowTheirPhase(string index)
    {
        var symbol = index + "100CE";
        var at = Open.AddMinutes(20);
        var quote = new HistoricalReplayQuote(symbol, at.AddMilliseconds(-100), 100) { BidPrice = 99, OfferPrice = 101 };
        HistoricalObservedEvaluation Tick(DateTimeOffset clock) => new(at, at.AddSeconds(-1), index, "regular", [])
        { PolicyAtUtc = at.AddSeconds(-1), ObservedQuotes = [quote], RequireExecutionClocks = true,
            EntryQuoteSymbols = [symbol], ExecutionClocks = [new("Entry", clock, symbol)] };
        Assert.Throws<InvalidDataException>(() => HistoricalPortfolioReplay.Run([], [], new WindowPolicy(symbol), Paper,
            Open, Open.AddMinutes(375), observedEvaluations: [Tick(at.AddMilliseconds(1))]));
        Assert.Throws<InvalidDataException>(() => HistoricalPortfolioReplay.Run([], [], new WindowPolicy(symbol), Paper,
            Open, Open.AddMinutes(375), observedEvaluations: [Tick(at.AddMilliseconds(-200))]));
    }

    [Theory]
    [InlineData("NIFTY")]
    [InlineData("SENSEX")]
    [InlineData("BANKNIFTY")]
    public void RestartRetainsBothEpochsAndMixedOrWrongBuildsReject(string index)
    {
        var frames = new List<ReplayInputFrame>();
        var tapes = new[] { new ReplayInputTape(), new ReplayInputTape() };
        for (var seconds = 0; seconds <= 21600; seconds += 5)
        {
            var at = Open.AddSeconds(seconds);
            var observation = new ReplayDecisionObservation(Guid.NewGuid(), Code(index), "regular", "entry", at, at, at,
                "CycleCompleted", "Observed", "{}", [], []);
            var tape = tapes[seconds < 10800 ? 0 : 1];
            var frame = tape.Prepare(Code(index), "regular", "decision-events", "System", at,
                [new("observation", JsonSerializer.Serialize(observation))]);
            tape.Apply(frame); frames.Add(frame);
        }
        ReplayInputFrame Seal(IEnumerable<ReplayInputFrame> heads)
        {
            var at = Open.AddMinutes(385);
            var seal = new ReplayInputSessionSeal(new(2026, 12, 4), Code(index), "regular", at, heads.Select(Ref).ToArray());
            return new ReplayInputTape().Prepare(Code(index), "regular", "session-seal", "System", at, [new("seal", JsonSerializer.Serialize(seal))]);
        }
        var heads = tapes.Select(x => x.Head!).ToArray();
        Assert.False(ReplayObservedInputReader.Read([.. frames, Seal(heads.Skip(1))], _ => { }).CompleteInputJournal);
        var complete = new List<ReplayInputFrame>(frames) { Seal(heads) };
        Assert.True(ReplayObservedInputReader.Read(complete, _ => { }).CompleteInputJournal);
        ReplayObservedInputReader.RequirePolicyBuild(complete, heads[0].PolicyBuildId!);
        Assert.Throws<InvalidDataException>(() => ReplayObservedInputReader.RequirePolicyBuild(complete, Guid.NewGuid().ToString("N")));
        string? previous = null;
        var changed = frames.Select(frame =>
        {
            if (frame.Epoch != heads[1].Epoch) return frame;
            var modified = frame with { BuildVersion = "different-build", PolicyBuildId = Guid.Empty.ToString("N"), PreviousHash = previous };
            var hash = (string)typeof(ReplayInputTape).GetMethod("Hash", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [modified])!;
            previous = hash;
            return modified with { Hash = hash };
        }).ToArray();
        var mixed = ReplayObservedInputReader.Read([.. changed, Seal([heads[0], changed[^1]])], _ => { });
        Assert.False(mixed.CompleteInputJournal);
        Assert.Contains(mixed.Issues, x => x.Contains("different application builds", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("NIFTY", false)]
    [InlineData("SENSEX", false)]
    [InlineData("BANKNIFTY", false)]
    [InlineData("NIFTY", true)]
    [InlineData("SENSEX", true)]
    [InlineData("BANKNIFTY", true)]
    public void JournalDelayDoesNotAgeAValidQuoteOrReviveAnOriginallyStaleQuote(string index, bool stale)
    {
        var symbol = index + "100CE";
        var policyAt = Open.AddMinutes(344).AddSeconds(59);
        var receivedAt = policyAt.AddMilliseconds(500);
        var checkedAt = policyAt.AddSeconds(stale ? 6 : 1);
        var available = policyAt.AddSeconds(120);
        var quote = new ReplayInputTape().Prepare(Code(index), "regular", "entry-option-quote", "Groww", receivedAt,
            [new("snapshot", JsonSerializer.Serialize(new { TradingSymbol = symbol,
                receivedAtUtc = receivedAt.AddSeconds(index == "NIFTY" && stale ? -6 : 0),
                quote = new TradingSystem.Application.Broker.GrowwQuote(100, receivedAt.ToUnixTimeMilliseconds(), 99, 150, 101, 150, null, null, null)
                    { ObservedAtUtc = receivedAt } }))]);
        var execution = new ReplayInputTape().Prepare(Code(index), "regular", "execution-clock-Entry", "SystemClock", checkedAt,
            [new("snapshot", JsonSerializer.Serialize(new ReplayExecutionClock("Entry", checkedAt, symbol)))]);
        var observation = new ReplayDecisionObservation(Guid.NewGuid(), Code(index), "regular", "entry", policyAt, available, checkedAt,
            "ExecutionClock", "Entry", "{}", [Ref(quote), Ref(execution)], []) { PolicyAtUtc = policyAt };
        var decision = new ReplayInputTape().Prepare(Code(index), "regular", "decision-events", "System", available,
            [new("observation", JsonSerializer.Serialize(observation))]);
        var timeline = HistoricalObservedInputTimeline.Build([quote, execution, decision], index, null);
        var scoped = Assert.Single(Assert.Single(timeline.Evaluations).ObservedQuotes);
        Assert.Equal(!stale, scoped.IsFreshAsOf(available, TimeSpan.FromSeconds(5)));
        Assert.False(scoped.IsFreshAsOf(available.AddTicks(1), TimeSpan.FromSeconds(5)));
        Assert.Equal(receivedAt.AddSeconds(index == "NIFTY" && stale ? -6 : 0), scoped.SourceReceivedAtUtc);
        Assert.Equal(index == "NIFTY" ? receivedAt : checkedAt, scoped.FreshnessCheckedAtUtc);
    }

    [Theory]
    [InlineData("NIFTY",false)]
    [InlineData("SENSEX",false)]
    [InlineData("BANKNIFTY",false)]
    [InlineData("NIFTY",true)]
    [InlineData("SENSEX",true)]
    [InlineData("BANKNIFTY",true)]
    public void AfterCommitProtectionQuoteUsesOnlyAnExactlyMatchingCausalReceipt(string index,bool futureQuote)
    {
        var symbol=index+"100CE";
        var acquired=Open.AddMinutes(30);
        var written=acquired.AddSeconds(2);
        var available=written.AddSeconds(1);
        var source=acquired.AddSeconds(futureQuote?1:-1);
        var engine=index=="NIFTY"?"regular":"positions";
        var quote=new ReplayInputTape().Prepare(Code(index),engine,"management-option-quote","Groww",written,
            [new("snapshot",JsonSerializer.Serialize(new {TradingSymbol=symbol,receivedAtUtc=acquired,
                quote=new TradingSystem.Application.Broker.GrowwQuote(100,source.ToUnixTimeMilliseconds(),99,150,101,150,null,null,null)
                    {ObservedAtUtc=source}}))]);
        var clock=new ReplayInputTape().Prepare(Code(index),engine,"execution-clock-Exit","SystemClock",written,
            [new("snapshot",JsonSerializer.Serialize(new ReplayExecutionClock("Exit",acquired,symbol)))]);
        var observation=new ReplayDecisionObservation(Guid.NewGuid(),Code(index),engine,"management",acquired,
            available,acquired,"PositionDecision","Observed","{}",[Ref(quote),Ref(clock)],[]) {PolicyAtUtc=acquired};
        var phase=new ReplayInputTape().Prepare(Code(index),engine,"decision-events","System",available,
            [new("observation",JsonSerializer.Serialize(observation))]);
        if(futureQuote)
        {
            Assert.Throws<InvalidDataException>(()=>HistoricalObservedInputTimeline.Build([quote,clock,phase],index,null));
            return;
        }
        var timeline=HistoricalObservedInputTimeline.Build([quote,clock,phase],index,null);
        var exact=Assert.Single(Assert.Single(timeline.Evaluations).ObservedQuotes);
        Assert.Equal(acquired,exact.AvailableAtUtc);
        Assert.Equal(acquired,exact.FreshnessCheckedAtUtc);
        Assert.True(exact.IsFreshAsOf(available,TimeSpan.FromSeconds(5)));
        Assert.False(exact.IsFreshAsOf(acquired.AddSeconds(5).AddTicks(1),TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("NIFTY")]
    [InlineData("SENSEX")]
    [InlineData("BANKNIFTY")]
    public void NestedChecksKeepTheirOwnClockRatherThanTheEntryOrLoggingClock(string index)
    {
        ReplayInputFrame Clock(string series, int second) => new ReplayInputTape().Prepare(Code(index), "regular", series,
            "SystemClock", Open.AddSeconds(second), [new("snapshot", JsonSerializer.Serialize(new
            { observedAtUtc = Open.AddSeconds(second), latestUnderlyingAtUtc = Open }))]);
        var invalidation = Clock("invalidation-clock", 1);
        var failed = Clock("failed-setup-clock", 2);
        var at = Open.AddSeconds(3);
        var observation = new ReplayDecisionObservation(Guid.NewGuid(), Code(index), "regular", "management", Open, at, at,
            "PositionDecision", "Observed", "{}", [Ref(invalidation), Ref(failed)], []) { PolicyAtUtc = Open };
        var decision = new ReplayInputTape().Prepare(Code(index), "regular", "decision-events", "System", at,
            [new("observation", JsonSerializer.Serialize(observation))]);
        var tick = Assert.Single(HistoricalObservedInputTimeline.Build([invalidation, failed, decision], index, null).Evaluations);
        Assert.Equal(Open, tick.PolicyAtUtc);
        Assert.Equal(Open.AddSeconds(1), tick.InvalidationClock!.EvaluatedAt);
        Assert.Equal(Open.AddSeconds(2), tick.FailedSetupClock!.EvaluatedAt);
        var invalid = tick with { FailedSetupClock = new(at.AddSeconds(1), Open) };
        Assert.Throws<InvalidDataException>(() => HistoricalPortfolioReplay.Run([], [], new WindowPolicy(index + "100CE"), Paper,
            Open, Open.AddMinutes(375), observedEvaluations: [invalid]));
    }

    [Fact]
    public void LegacyFinalPhaseCompletesAcquisitionWithoutConsumingIntermediateEntryInputs()
    {
        var tape = new ReplayInputTape(); var cycle = Guid.NewGuid();
        var frames = new List<ReplayInputFrame>();
        foreach (var phase in new[] { "EntryDecision", "FinalEntryTiming" })
        {
            var at = Open.AddSeconds(frames.Count + 1);
            var observation = new ReplayDecisionObservation(cycle, "nifty", "regular", "entry", Open, at, at,
                phase, "Not an instruction to enter", "{}", [], []) { PolicyAtUtc = Open };
            var frame = tape.Prepare("nifty", "regular", "decision-events", "System", at,
                [new("observation", JsonSerializer.Serialize(observation))]);
            tape.Apply(frame); frames.Add(frame);
        }
        var timeline = HistoricalObservedInputTimeline.Build(frames, "NIFTY", null);
        Assert.False(timeline.Evaluations[0].EvaluateEntry);
        Assert.False(timeline.Evaluations[0].CompletesAcquisitionCycle);
        Assert.True(timeline.Evaluations[1].EvaluateEntry);
        Assert.True(timeline.Evaluations[1].CompletesAcquisitionCycle);
    }

    [Fact]
    public void NiftyQueryCrossingAMinuteUsesOnlyItsExplicitlyQueriedCompletedCandle()
    {
        var at=Open.AddMinutes(1);
        var spot=new ReplayInputTape().Prepare("nifty","regular","spot-session","Groww",at.AddMilliseconds(20),
            [new("c",JsonSerializer.Serialize(new {Source="Groww",OpenTimeUtc=Open,IntervalSeconds=60,
                Open=100,High=101,Low=99,Close=100,Volume=10L,IsValid=true}))]);
        var observation=new ReplayDecisionObservation(Guid.NewGuid(),"nifty","regular","entry",
            at.AddMilliseconds(-80),at.AddMilliseconds(40),at.AddMilliseconds(40),
            "EntryDecision","Observed","{}",[Ref(spot)],[]){PolicyAtUtc=at.AddMilliseconds(-80)};
        var decision=new ReplayInputTape().Prepare("nifty","regular","decision-events","System",observation.ObservedAtUtc,
            [new("observation",JsonSerializer.Serialize(observation))]);
        var tick=Assert.Single(HistoricalObservedInputTimeline.Build([spot,decision],"NIFTY",null).Evaluations);
        Assert.Equal(at,tick.PolicyAtUtc);
        Assert.Equal(observation.CycleStartedAtUtc,tick.CycleStartedAtUtc);
        Assert.Empty(tick.ExecutionClocks); // A valid input is not permission to invent a fill.
    }

    private sealed class WindowPolicy(string symbol) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "clock-admission-regression";
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) =>
            frame.OpenPositions.Count == 0 && frame.ClosedTrades.Count == 0 &&
            IndexEntryWindowPolicy.AllowsEntry(TimeOnly.FromDateTime(frame.Market.EvaluationAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime),
                new(9, 30), new(15, 0))
                ? [new(symbol, frame.Market.AvailableAtUtc, "Clock test", 1, 150) { LotSize = 30, PlannedStopPrice = 95,
                    PlannedTargetPrice = 120, RequiresDeferredQuoteAdmission = true, StrategyDecisionAtUtc = frame.Market.EvaluationAtUtc }] : [];
        public HistoricalReplayCandidate? AssessDeferredEntry(HistoricalReplayPortfolioFrame frame, HistoricalReplayCandidate pending,
            HistoricalReplayQuote quote) => pending with { DecidedAtUtc = quote.AvailableAtUtc, RequiresDeferredQuoteAdmission = false };
    }
}
