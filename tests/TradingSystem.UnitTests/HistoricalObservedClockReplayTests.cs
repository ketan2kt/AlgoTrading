using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class HistoricalObservedClockReplayTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 4, 3, 45, 0, TimeSpan.Zero);
    private static readonly string[] Markets = ["NIFTY", "SENSEX", "BANKNIFTY"];
    private static readonly HistoricalReplayParameters Paper = HistoricalReplayParameters.Default with
    { EntrySlippagePercent = 0, ExitSlippagePercent = 0, MinimumMinutesBetweenEntries = 0 };
    private static HistoricalReplayBar Bar(string symbol, decimal close) =>
        new(At, 60, close, close + 1, close - 1, close) { Symbol = symbol, Source = "Groww" };

    [Fact]
    public void SameCandleRevisionIsReplayedAtItsObservedClockNotAtTheFinalClose()
    {
        var policy = new Observer();
        HistoricalObservedEvaluation[] ticks = [new(At.AddSeconds(70), At.AddSeconds(69), "NIFTY", "regular", [Bar("NIFTY", 100)]),
            new(At.AddSeconds(80), At.AddSeconds(79), "NIFTY", "regular", [Bar("NIFTY", 102)])];
        HistoricalPortfolioReplay.Run([], [], policy, HistoricalReplayParameters.Default, At, At.AddMinutes(5), observedEvaluations: ticks);
        Assert.Equal([100m, 102m], policy.Closes);
        Assert.Equal([At.AddSeconds(70), At.AddSeconds(80)], policy.Clocks);
    }

    [Fact]
    public void CoincidentMarketClocksRetainEveryMarketsContextAndSnapshot()
    {
        var policy = new Observer();
        var ticks = Markets.Select((market, i) =>
            new HistoricalObservedEvaluation(At.AddSeconds(70), At.AddSeconds(69), market, "regular", [Bar(market, 100 + i)])).ToArray();
        HistoricalPortfolioReplay.Run([], [], policy, HistoricalReplayParameters.Default, At, At.AddMinutes(5), observedEvaluations: ticks);
        Assert.Equal(3, Assert.Single(policy.Contexts).Clocks.Count);
        Assert.All(ticks, x => Assert.True(policy.Contexts[0].AllowsEntry(x.Market)));
        Assert.Equal(3, Assert.Single(policy.BarCounts));
    }

    [Fact]
    public void UnsupportedArchivedPolicyCannotSilentlyUseFinalCandles()
    {
        HistoricalObservedEvaluation[] ticks = [new(At.AddSeconds(70), At.AddSeconds(69), "NIFTY", "regular", [Bar("NIFTY", 100)])];
        Assert.Throws<InvalidOperationException>(() => HistoricalPortfolioReplay.Run([], [], new Legacy(),
            HistoricalReplayParameters.Default, At, At.AddMinutes(5), observedEvaluations: ticks));
    }

    [Fact]
    public void FutureNativeCandleInAnObservedSnapshotIsRejected()
    {
        HistoricalObservedEvaluation[] ticks = [new(At.AddSeconds(30), At.AddSeconds(29), "NIFTY", "regular", [Bar("NIFTY", 100)])];
        Assert.Throws<ArgumentException>(() => HistoricalPortfolioReplay.Run([], [], new Observer(),
            HistoricalReplayParameters.Default, At, At.AddMinutes(5), observedEvaluations: ticks));
    }

    [Theory]
    [InlineData("NIFTY", "NIFTY100CE", 88)]
    [InlineData("SENSEX", "SENSEX100CE", 90)]
    [InlineData("BANKNIFTY", "BANKNIFTY100CE", 90)]
    public void PaperUsesThePollingQuoteWithoutWaitingForAnotherTick(string market, string symbol, int exitPrice)
    {
        HistoricalObservedEvaluation[] ticks = [
            new(At.AddSeconds(70), At.AddSeconds(69), market, "regular", [Bar(market, 100)]),
            new(At.AddSeconds(80), At.AddSeconds(79), market, market == "NIFTY" ? "regular" : "positions", [Bar(market, 101)])];
        HistoricalReplayQuote[] quotes = [
            new(symbol, At.AddSeconds(69), 99) { Source = "Groww", BidPrice = 98, OfferPrice = 100, OfferQuantity = 1 },
            new(symbol, At.AddSeconds(79), 90) { Source = "Groww", BidPrice = 88, OfferPrice = 91, BidQuantity = 1 }];
        var result = HistoricalPortfolioReplay.Run([], quotes, new PaperPolicy(symbol), Paper, At, At.AddMinutes(5),
            observedEvaluations: ticks, observedPaperExecution: true);
        var fill = Assert.Single(result.Trades);
        Assert.Equal(At.AddSeconds(70), fill.EntryAtUtc);
        Assert.Equal(At.AddSeconds(80), fill.ExitAtUtc);
        Assert.Equal(100m, fill.EntryPrice);
        Assert.Equal(exitPrice, fill.ExitPrice);
        Assert.Equal((exitPrice - 100m) * 650, fill.GrossPnl);
        Assert.Equal(fill.GrossPnl - fill.Costs, fill.NetPnl);
    }

    [Fact]
    public void PaperSemanticsCannotSilentlyRelaxTheLiquidityResearchModel()
    {
        Assert.Throws<ArgumentException>(() => HistoricalPortfolioReplay.Run([], [], new Observer(), Paper,
            At, At.AddMinutes(5), observedPaperExecution: true));
        HistoricalObservedEvaluation[] ticks = [new(At.AddSeconds(70), At, "NIFTY", "regular", [Bar("NIFTY", 100)])];
        Assert.Throws<ArgumentException>(() => HistoricalPortfolioReplay.Run([], [], new Observer(),
            Paper with { RequireDisplayedFillSize = true }, At, At.AddMinutes(5),
            observedEvaluations: ticks, observedPaperExecution: true));
    }

    private sealed class PaperPolicy(string symbol) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "paper-semantics-test";
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) =>
            frame.OpenPositions.Count == 0 && frame.ClosedTrades.Count == 0 ?
            [new(symbol, frame.Market.AvailableAtUtc, "Test", 1, 650)
                { LotSize = 130, PlannedStopPrice = 95, PlannedTargetPrice = 120 }] : [];
    }

    [Fact]
    public void QueryingAnOldObservationDoesNotRenewItsSourceAge()
    {
        var quote = new HistoricalReplayQuote("NIFTY", At.AddSeconds(40), 100)
        { Source = "Groww", SourceReceivedAtUtc = At, SourceAtUtc = At };
        Assert.False(quote.IsFreshAsOf(At.AddSeconds(40), TimeSpan.FromSeconds(30)));
        var scoped = quote with { FreshnessCheckedAtUtc = At.AddSeconds(29), FreshnessScopeAtUtc = At.AddSeconds(40) };
        Assert.True(scoped.IsFreshAsOf(At.AddSeconds(40), TimeSpan.FromSeconds(30)));
        Assert.False(scoped.IsFreshAsOf(At.AddSeconds(41), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void SameTimestampDecisionsForOneMarketStaySequential()
    {
        var policy = new Observer();
        HistoricalObservedEvaluation[] ticks = [new(At.AddSeconds(70), At.AddSeconds(69), "NIFTY", "regular", [Bar("NIFTY", 100)]),
            new(At.AddSeconds(70), At.AddSeconds(69), "NIFTY", "regular", [Bar("NIFTY", 102)])];
        HistoricalPortfolioReplay.Run([], [], policy, Paper, At, At.AddMinutes(5), observedEvaluations: ticks);
        Assert.Equal([100m, 102m], policy.Closes);
    }

    [Fact]
    public void MissingPrimaryReadIsNotHiddenByHealthyBackupIndexTraffic()
    {
        var policy = new Observer();
        HistoricalObservedEvaluation[] ticks = [new(At.AddSeconds(70), At.AddSeconds(69), "NIFTY", "regular", [Bar("NIFTY", 100)])
            { UnavailableQuoteSymbols = ["NIFTY"] }];
        HistoricalReplayQuote[] quotes = [new("NIFTY", At.AddSeconds(69), 100) { Source = "Upstox" }];
        HistoricalPortfolioReplay.Run([], quotes, policy, Paper, At, At.AddMinutes(5), observedEvaluations: ticks, observedPaperExecution: true);
        Assert.False(Assert.Single(policy.IndexQuotePresent));
    }

    [Fact]
    public void CapturedRestInputWinsOverANewerTickThatThePaperCycleNeverRead()
    {
        const string symbol = "BANKNIFTY100CE";
        var captured = new HistoricalReplayQuote(symbol, At.AddSeconds(68), 99) { Source = "Groww", BidPrice = 98, OfferPrice = 100 };
        HistoricalObservedEvaluation[] ticks = [
            new(At.AddSeconds(70), At.AddSeconds(67), "BANKNIFTY", "regular", [Bar("BANKNIFTY", 100)]) { ObservedQuotes = [captured] },
            new(At.AddSeconds(80), At.AddSeconds(79), "BANKNIFTY", "positions", [Bar("BANKNIFTY", 101)])];
        HistoricalReplayQuote[] quotes = [
            new(symbol, At.AddSeconds(69), 119) { Source = "Groww", BidPrice = 118, OfferPrice = 120 },
            new(symbol, At.AddSeconds(79), 90) { Source = "Groww", BidPrice = 88, OfferPrice = 91 }];
        var result = HistoricalPortfolioReplay.Run([], quotes, new PaperPolicy(symbol), Paper, At, At.AddMinutes(5),
            observedEvaluations: ticks, observedPaperExecution: true);
        Assert.Equal(100, Assert.Single(result.Trades).EntryPrice);
    }

    [Fact]
    public void PaperPartialAndTerminalExitUseTheirOwnPollingQuotesAndAllocateCostsOnce()
    {
        const string symbol = "BANKNIFTY100CE";
        HistoricalObservedEvaluation[] ticks = [
            new(At.AddSeconds(70), At.AddSeconds(69), "BANKNIFTY", "regular", [Bar("BANKNIFTY", 100)]),
            new(At.AddSeconds(80), At.AddSeconds(79), "BANKNIFTY", "positions", [Bar("BANKNIFTY", 101)]),
            new(At.AddSeconds(90), At.AddSeconds(89), "BANKNIFTY", "positions", [Bar("BANKNIFTY", 102)])];
        HistoricalReplayQuote[] quotes = [new(symbol, At.AddSeconds(69), 100), new(symbol, At.AddSeconds(79), 110), new(symbol, At.AddSeconds(89), 120)];
        var result = HistoricalPortfolioReplay.Run([], quotes, new ReductionPolicy(symbol), Paper, At, At.AddMinutes(5),
            observedEvaluations: ticks, observedPaperExecution: true);
        Assert.Equal(2, result.Trades.Count);
        Assert.True(result.Trades[0].IsPartialExit);
        Assert.Equal(50, result.Trades[0].Quantity);
        Assert.Equal(110, result.Trades[0].ExitPrice);
        Assert.Equal(100, result.Trades[1].Quantity);
        Assert.Equal(120, result.Trades[1].ExitPrice);
        Assert.Equal(2500, result.Trades.Sum(x => x.GrossPnl));
        Assert.Equal(2500 - result.Trades.Sum(x => x.Costs), result.NetPnl);
    }

    private sealed class ReductionPolicy(string symbol) : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "partial-paper-test";
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) =>
            frame.OpenPositions.Count == 0 ? [new(symbol, frame.Market.AvailableAtUtc, "Test", 1, 150)
            { LotSize = 50, PlannedStopPrice = 80, PlannedTargetPrice = 200 }] : [];
        public IReadOnlyList<HistoricalReplayPartialExit> EvaluatePartialExits(HistoricalReplayPortfolioFrame frame) =>
            frame.OpenPositions.Count == 1 && frame.CompletedFills.Count == 0 && frame.Market.AvailableAtUtc == At.AddSeconds(80)
                ? [new(symbol, frame.Market.AvailableAtUtc, 50, "PartialProfit")] : [];
        public IReadOnlyList<HistoricalReplayExitRequest> EvaluateExits(HistoricalReplayPortfolioFrame frame) =>
            frame.OpenPositions.Count == 1 && frame.Market.AvailableAtUtc == At.AddSeconds(90)
                ? [new(symbol, frame.Market.AvailableAtUtc, "TestExit")] : [];
    }

    private sealed class Observer : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "observed-clock-contract-test";
        public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
        public List<decimal> Closes { get; } = [];
        public List<DateTimeOffset> Clocks { get; } = [];
        public List<int> BarCounts { get; } = [];
        public List<HistoricalObservedEvaluationContext> Contexts { get; } = [];
        public List<bool> IndexQuotePresent { get; } = [];
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame)
        {
            Closes.Add(frame.Market.CompletedBars[0].Close);
            Clocks.Add(frame.Market.AvailableAtUtc);
            BarCounts.Add(frame.Market.CompletedBars.Count);
            Contexts.Add(frame.Market.ObservedEvaluation!);
            IndexQuotePresent.Add(frame.Market.LatestQuotes.ContainsKey("NIFTY"));
            return [];
        }
    }
    private sealed class Legacy : IHistoricalReplayPortfolioPolicy
    {
        public string CodeVersion => "legacy";
        public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) => [];
    }
}
