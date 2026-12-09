using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class ObservedPaperReplayRegressionTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 4, 4, 0, 0, TimeSpan.Zero);
    private static readonly HistoricalReplayParameters Paper = SessionPolicyReceipt.ComparisonExecution with
    { ObservedPaperExecution = true, RequireDisplayedFillSize = false, EntrySlippagePercent = 0, ExitSlippagePercent = 0 };

    [Theory]
    [InlineData("NIFTY", false)] [InlineData("SENSEX", false)] [InlineData("BANKNIFTY", false)]
    [InlineData("NIFTY", true)] [InlineData("SENSEX", true)] [InlineData("BANKNIFTY", true)]
    public void SlowAcquisitionDoesNotExpireSignalButStaleReturnedQuoteStillFails(string index, bool stale)
    {
        var symbol = index + "100CE";
        var policy = new AdmissionPolicy(symbol);
        var result = HistoricalPortfolioReplay.Run([], [], policy, Paper, At, At.AddMinutes(1), observedEvaluations:
        [new(At, At, index, "regular", []) { Phase = "EntryDecision", EntryQuoteSymbols = [] },
         new(At.AddSeconds(15), At, index, "regular", []) { Phase = "CycleCompleted", EntryQuoteSymbols = [symbol],
             ObservedQuotes = [new(symbol, At.AddSeconds(15), 100) { BidPrice = 100, OfferPrice = 100,
                 SourceReceivedAtUtc = At.AddSeconds(stale ? 9 : 15) }] },
         new(At.AddSeconds(20), At.AddSeconds(20), index, "positions", []) { EvaluateEntry = false,
             ObservedQuotes = [new(symbol, At.AddSeconds(20), 90) { BidPrice = 90, OfferPrice = 90 }] }]);
        Assert.Equal(stale ? 0 : 1, result.CompletedPositions.Count);
        Assert.Equal(At, policy.OriginalSignalAt);
    }

    [Theory]
    [InlineData("NIFTY")] [InlineData("SENSEX")] [InlineData("BANKNIFTY")]
    public void CompletedUnfilledPaperAttemptCannotShadowNextCyclesSameContract(string index)
    {
        var symbol = index + "100CE";
        var policy = new AdmissionPolicy(symbol);
        var result = HistoricalPortfolioReplay.Run([], [], policy, Paper, At, At.AddMinutes(1), observedEvaluations:
        [new(At, At, index, "regular", []) { Phase = "CycleCompleted", EntryQuoteSymbols = [] },
         new(At.AddSeconds(2), At.AddSeconds(2), index, "regular", []) { Phase = "CycleCompleted", EntryQuoteSymbols = [symbol],
             ObservedQuotes = [new(symbol, At.AddSeconds(2), 100) { BidPrice = 100, OfferPrice = 100 }] },
         new(At.AddSeconds(5), At.AddSeconds(5), index, "positions", []) { EvaluateEntry = false,
             ObservedQuotes = [new(symbol, At.AddSeconds(5), 90) { BidPrice = 90, OfferPrice = 90 }] }]);
        Assert.Single(result.CompletedPositions);
        Assert.Equal(At.AddSeconds(2), policy.OriginalSignalAt);
        Assert.Equal(0, result.MissingEntryQuoteCount);
    }

    [Theory]
    [InlineData("SENSEX", "BSE")] [InlineData("BANKNIFTY", "NSE")]
    public void ObservedPaperPartialCostsMatchActualPerTrancheRoundTrips(string index, string exchange)
    {
        var symbol = index + "100CE";
        var result = HistoricalPortfolioReplay.Run([], [], new AdmissionPolicy(symbol, partial: true), Paper, At, At.AddMinutes(1),
            contractExchanges: new Dictionary<string, string> { [symbol] = exchange }, observedEvaluations:
        [new(At, At, index, "regular", []) { Phase = "CycleCompleted", EntryQuoteSymbols = [symbol],
             ObservedQuotes = [new(symbol, At, 100) { BidPrice = 100, OfferPrice = 100 }] },
         new(At.AddSeconds(2), At.AddSeconds(2), index, "positions", []) { EvaluateEntry = false,
             ObservedQuotes = [new(symbol, At.AddSeconds(2), 110) { BidPrice = 110, OfferPrice = 110 }] },
         new(At.AddSeconds(5), At.AddSeconds(5), index, "positions", []) { EvaluateEntry = false,
             ObservedQuotes = [new(symbol, At.AddSeconds(5), 90) { BidPrice = 90, OfferPrice = 90 }] }]);
        Assert.Equal(2, result.Trades.Count);
        foreach (var fill in result.Trades)
            Assert.Equal(PaperTradingCostModel.CalculateOptionCharges([
                new(PaperOptionTransactionSide.Buy, 100, fill.Quantity),
                new(PaperOptionTransactionSide.Sell, fill.ExitPrice, fill.Quantity)], exchange).Total, fill.Costs);
    }

    [Theory]
    [InlineData("NIFTY")] [InlineData("SENSEX")] [InlineData("BANKNIFTY")]
    public void AnchoredComparisonPreservesOriginalUntilActionablePolicyDivergenceThenClosesReplacement(string index)
    {
        var first = index + "100CE"; var replacement = index + "200CE";
        HistoricalReplayQuote Quote(string symbol, int second, decimal price) => new(symbol, At.AddSeconds(second), price)
            { BidPrice = price, OfferPrice = price };
        HistoricalObservedEvaluation Tick(int second, string engine) => new(At.AddSeconds(second), At.AddSeconds(second), index, engine, [])
            { Phase = "CycleCompleted", CompletesAcquisitionCycle = true, RequireExecutionClocks = true,
              EntryQuoteSymbols = [], ManagedSymbols = [], EvaluateEntry = engine == "regular" };
        HistoricalObservedEvaluation[] clocks = [Tick(-5, "regular"), Tick(0, "regular") with
            { EntryQuoteSymbols = [first], ExecutionClocks = [new("Entry", At, first)], ObservedQuotes = [Quote(first, 0, 100)] },
            Tick(1, "regular"), Tick(5, "positions") with
            { ManagedSymbols = [first], ExecutionClocks = [new("Management", At.AddSeconds(5), first)], ObservedQuotes = [Quote(first, 5, 90)] }];
        HistoricalReplayQuote[] archive = [Quote(first, -5, 100), Quote(first, 0, 100), Quote(first, 1, 500),
            Quote(replacement, 1, 110), Quote(first, 5, 90), Quote(replacement, 5, 112)];
        HistoricalReplayResult Run(bool change, out HistoricalEntryComparisonPolicy wrapper)
        {
            var rules = new HistoricalEntryComparisonPolicy(index, new SwitchPolicy(index, false), new SwitchPolicy(index, change));
            wrapper = rules;
            return HistoricalPortfolioReplay.Run([], archive, rules, Paper, At.AddSeconds(-5), At.AddSeconds(10),
                observedEvaluations: clocks, counterfactualMarket: _ => rules.Diverged);
        }
        var control = Run(false, out var unchanged);
        Assert.False(unchanged.Diverged);
        var original = Assert.Single(control.CompletedPositions);
        Assert.Equal(first, original.Symbol); Assert.Equal(100, original.EntryPrice); Assert.Equal(90, original.ExitPrice);
        var proposal = Run(true, out var changed);
        Assert.True(changed.Diverged);
        var filled = Assert.Single(proposal.CompletedPositions);
        Assert.Equal(replacement, filled.Symbol); Assert.Equal(At.AddSeconds(1), filled.EntryAtUtc);
        Assert.Equal(110, filled.EntryPrice); Assert.Equal(112, filled.ExitPrice);
        Assert.Equal(0, proposal.MissingEntryQuoteCount + proposal.MissingExitQuoteCount);
    }

    private sealed class SwitchPolicy(string index, bool changed) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "anchored-comparison-fixture";
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame)
        {
            if (frame.OpenPositions.Count > 0 || frame.ClosedTrades.Count > 0 || changed && frame.Market.AvailableAtUtc == At) return [];
            var symbol = index + (changed && frame.Market.AvailableAtUtc > At ? "200CE" : "100CE");
            return [new(symbol, frame.Market.AvailableAtUtc, CodeVersion, 1, 150)
                { LotSize = 30, PlannedStopPrice = 95, PlannedTargetPrice = 600, PlannedExitAtUtc = At.AddSeconds(5) }];
        }
    }

    [Theory]
    [InlineData("NIFTY")] [InlineData("SENSEX")] [InlineData("BANKNIFTY")]
    public void RemovingAnAlreadyUnexecutedRequestCannotUnlockUnrelatedAlternateTrades(string index)
    {
        var rules = new HistoricalEntryComparisonPolicy(index, new SwitchPolicy(index, false), new SwitchPolicy(index, true));
        var clock = new HistoricalObservedEvaluationClock(index, "regular", At, Guid.NewGuid())
            { RequireExecutionClocks = true, EntryQuoteSymbols = [] };
        HistoricalReplayPortfolioFrame Frame(HistoricalObservedEvaluationClock tick) => new(new(At, [],
            new Dictionary<string, HistoricalReplayQuote>()) { ObservedEvaluation = new([tick]) }, null, []);
        Assert.Empty(rules.Evaluate(Frame(clock)));
        Assert.False(rules.Diverged);
        Assert.Empty(rules.Evaluate(Frame(clock with { ExecutionClocks = [new("Entry", At, index + "100CE")] })));
        Assert.True(rules.Diverged);
    }

    [Theory]
    [InlineData("NIFTY")] [InlineData("SENSEX")] [InlineData("BANKNIFTY")]
    public void OpportunityMetadataCannotUnlockAlternateQuotesForAnIdenticalRequest(string index)
    {
        var rules = new HistoricalEntryComparisonPolicy(index,
            new MetadataPolicy(index, false), new MetadataPolicy(index, true));
        var frame = new HistoricalReplayPortfolioFrame(new(At, [],
            new Dictionary<string, HistoricalReplayQuote>()), null, []);
        Assert.NotNull(Assert.Single(rules.Evaluate(frame)).EntryOpportunity);
        Assert.False(rules.Diverged);
        var pending = Assert.Single(rules.Evaluate(frame));
        Assert.Null(rules.AssessDeferredEntry(frame, pending, new(pending.Symbol, At, 100)));
        Assert.True(rules.Diverged); // Its actual rejection, not its annotation, changes execution.
    }

    private sealed class MetadataPolicy(string index, bool annotated) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "metadata-is-not-entry-divergence";
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) =>
            [new(index + "100CE", frame.Market.AvailableAtUtc, CodeVersion, 1, 150)
            {
                EntryOpportunity = annotated ? new(index == "BANKNIFTY" ? "bank-nifty" : index.ToLowerInvariant(),
                    CodeVersion, TradingSystem.Domain.Trading.Direction.Buy, EntryOpportunityPlaybook.Continuation,
                    At, At.AddMinutes(2), 100, 95, 105, 95,
                    MarketOptionPositionPolicy.ExitPlan("sensex", CodeVersion), false) : null,
                SensexResumptionBreak = annotated && index == "SENSEX" ? new(
                    TradingSystem.Domain.Trading.Direction.Buy, 100, 95, At) : null
            }];
        public HistoricalReplayCandidate? AssessDeferredEntry(HistoricalReplayPortfolioFrame frame,
            HistoricalReplayCandidate pending, HistoricalReplayQuote quote) =>
                pending.EntryOpportunity is not null || pending.SensexResumptionBreak is not null ? null : pending;
    }

    [Fact]
    public void SameArchivedAndRevisedAdmissionConstraintsDoNotUnlockReplacementTrades()
    {
        var rules = new HistoricalEntryComparisonPolicy("SENSEX",
            new MetadataPolicy("SENSEX", true), new MetadataPolicy("SENSEX", true));
        var frame = new HistoricalReplayPortfolioFrame(new(At, [],
            new Dictionary<string, HistoricalReplayQuote>()), null, []);
        var pending = Assert.Single(rules.Evaluate(frame));
        Assert.Null(rules.AssessDeferredEntry(frame, pending, new(pending.Symbol, At, 100)));
        Assert.False(rules.Diverged);
    }

    private sealed class AdmissionPolicy(string symbol, bool partial = false) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "observed-paper-regression";
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public DateTimeOffset? OriginalSignalAt { get; private set; }
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) =>
            frame.OpenPositions.Count == 0 && frame.ClosedTrades.Count == 0
                ? [new(symbol, frame.Market.AvailableAtUtc, CodeVersion, 1, 150)
                    { LotSize = 30, PlannedStopPrice = 95, PlannedTargetPrice = 120,
                      RequiresDeferredQuoteAdmission = true, StrategyDecisionAtUtc = frame.Market.EvaluationAtUtc }] : [];
        public HistoricalReplayCandidate? AssessDeferredEntry(HistoricalReplayPortfolioFrame frame, HistoricalReplayCandidate pending,
            HistoricalReplayQuote quote)
        {
            OriginalSignalAt = pending.StrategyDecisionAtUtc;
            return quote.AvailableAtUtc - pending.DecidedAtUtc > TimeSpan.FromSeconds(5) ||
                !quote.IsFreshAsOf(frame.Market.AvailableAtUtc, TimeSpan.FromSeconds(5)) ? null :
                pending with { DecidedAtUtc = quote.AvailableAtUtc, RequiresDeferredQuoteAdmission = false };
        }
        public IReadOnlyList<HistoricalReplayPartialExit> EvaluatePartialExits(HistoricalReplayPortfolioFrame frame) =>
            partial && frame.OpenPosition is { Quantity: 150 } && frame.Market.AvailableAtUtc == At.AddSeconds(2)
                ? [new(symbol, frame.Market.AvailableAtUtc, 60, "Partial")] : [];
    }
}
