using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.UnitTests;

public sealed class SwingOpportunityTests
{
    private static readonly DateOnly Start = new(2026, 9, 1);
    private static SwingDay Day(int i, decimal close = 100) => new(Start.AddDays(i), close, close + 1, close - 1, close, 10000, 1000);
    private static SwingDay[] History() => Enumerable.Range(0, 25).Select(i => Day(i)).Append(Day(25, 110)).ToArray();
    private static SwingContract Contract(string market = "NIFTY") => new("exact-dec-contract", market, market == "SENSEX" ? "BSE" : "NSE", "CE", 110, Start.AddDays(80), market == "NIFTY" ? 65 : 20);
    private static SwingContractSnapshot Snapshot() => new(Contract(), new(Start.AddDays(25), 10, 11, 9, 10, 65000, 6500));
    private static SwingPriceBar Price(int day, decimal open, decimal high, decimal low, decimal close, int minute = 15) =>
        new(new DateTimeOffset(Start.AddDays(day).ToDateTime(new TimeOnly(9, minute)), TimeSpan.FromHours(5.5)), open, high, low, close, 650, 1);
    private static SwingReplayReport Replay(SwingPriceBar[] prices, SwingReplayOptions? options = null, SwingDay[]? optionDays = null,
        string marketName = "NIFTY", SwingDay[]? marketDays = null)
    {
        IReadOnlyList<SwingDay> market = History().Concat([Day(26, 112), Day(27, 114), Day(28, 116)]).ToArray();
        var option = optionDays ?? new[] { Snapshot().Day, Snapshot().Day with { Date = Start.AddDays(26) },
            Snapshot().Day with { Date = Start.AddDays(27) }, Snapshot().Day with { Date = Start.AddDays(28) } };
        return SwingOpportunityReplay.Run(new Dictionary<string, IReadOnlyList<SwingDay>> { [marketName] = marketDays ?? market },
            [new(Contract(marketName), option, prices)], options ?? new());
    }

    [Fact]
    public void SignalUsesOnlyCompletedPastDataAndShowsSeparateWatchStatus()
    {
        var a = SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), History(), [Snapshot()]);
        var b = SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), History().Append(Day(26, 1000)).ToArray(), [Snapshot()]);
        Assert.Equal(a.Signal, b.Signal);
        Assert.Equal("BaseRecovery", a.Signal!.Setup);
        Assert.Equal("Watchlist", a.Status);
        Assert.StartsWith("WatchOnly", Assert.Single(a.Candidates).Status);
        Assert.NotNull(a.Candidates[0].PremiumScenario);
    }

    [Fact]
    public void FutureVolumeAndMissingAsOfQuoteCannotQualifyAContract()
    {
        var s = Snapshot() with { Day = Snapshot().Day with { Date = Start.AddDays(26) } };
        var r = SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), History(), [s]);
        Assert.Equal("NoEligibleContract", r.Status);
        Assert.Contains(r.Reasons, x => x.Contains("stale", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(0, 6500)]
    [InlineData(64999, 0)]
    [InlineData(3000, 6500)]
    public void LowLiquidityAndUnknownOiRemainVisibleButNotCandidates(long volume, int oi)
    {
        var s = Snapshot() with { Day = Snapshot().Day with { Volume = volume, OpenInterest = oi } };
        Assert.Empty(SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), History(), [s]).Candidates);
    }

    [Fact]
    public void DuplicateInvalidAndStaleDailyHistoriesFailExplicitly()
    {
        Assert.Throws<ArgumentException>(() => SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), History().Append(Day(25)).ToArray(), []));
        Assert.Throws<ArgumentException>(() => SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), [Day(0) with { Low = 200 }], []));
        Assert.Equal("Stale", SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(26), History(), []).Status);
        Assert.Equal("WarmingUp", SwingOpportunityScanner.Scan("NIFTY", Start, [Day(0)], []).Status);
    }

    [Fact]
    public void TargetUsesOriginalContractAndExistingCharges()
    {
        var r = Replay([Price(26, 10, 22, 9, 21)]);
        var t = r.Trades[0];
        Assert.Equal("Target", t.Outcome);
        Assert.Equal(10.05m, t.Entry);
        Assert.Equal(19.9995m, t.Exit);
        var fee = PaperTradingCostModel.CalculateOptionCharges([new(PaperOptionTransactionSide.Buy, t.Entry, 65),
            new(PaperOptionTransactionSide.Sell, t.Exit!.Value, 65)]).Total;
        Assert.Equal(fee, t.Costs);
        Assert.Equal((t.Exit - t.Entry) * 65 - fee, t.Net);
        Assert.Equal("exact-dec-contract", t.Contract);
    }

    [Fact]
    public void AmbiguousCandleIsNotInventedAsAWinningFill()
    {
        var r = Replay([Price(26, 10, 22, 6, 11)]);
        Assert.Equal("Ambiguous", Assert.Single(r.Trades).Outcome);
        Assert.Equal(0, r.ClosedNet);
        Assert.Null(r.Trades[0].Net);
        Assert.Contains(r.Skipped, x => x.Contains("no stacking", StringComparison.Ordinal));
    }

    [Fact]
    public void OvernightGapStopDoesNotFillAtTheOriginalStopPrice()
    {
        var r = Replay([Price(26, 10, 11, 9, 10), Price(27, 5, 6, 4, 5)]);
        Assert.Equal("GapStop", r.Trades[0].Outcome);
        Assert.Equal(4.975m, r.Trades[0].Exit);
        Assert.True(r.Trades[0].Net < 0);
    }

    [Fact]
    public void MissingSessionIsExcludedAndCannotEnableAReplacementTrade()
    {
        var r = Replay([Price(26, 10, 11, 9, 10), Price(28, 23, 24, 22, 23)],
            optionDays: [Snapshot().Day, Snapshot().Day with { Date = Start.AddDays(26) }, Snapshot().Day with { Date = Start.AddDays(28) }]);
        var t = Assert.Single(r.Trades);
        Assert.Equal("MissingSession", t.Outcome);
        Assert.Null(t.Net);
        Assert.Null(t.MarkedNet);
        Assert.Equal(0, r.ClosedNet);
    }

    [Fact]
    public void OpenPositionIsNotCountedAsRealizedProfitOrStacked()
    {
        var r = Replay([Price(26, 10, 11, 9, 10), Price(27, 11, 12, 10, 11), Price(28, 12, 13, 11, 12)]);
        var t = Assert.Single(r.Trades);
        Assert.Equal("Open", t.Outcome);
        Assert.Null(t.Net);
        Assert.True(t.MarkedNet > 0);
        Assert.Equal(0, r.ClosedNet);
        Assert.Equal(t.Capital, r.PeakPremiumCapital);
    }

    [Fact]
    public void EntryCannotMoveToAnotherDayWhenRequestedTimeIsUnavailable()
    {
        var r = Replay([Price(27, 10, 22, 9, 21)], new(EntryDelayMinutes: 5));
        Assert.Equal("EntryUnavailable", r.Trades[0].Outcome);
        Assert.Null(r.Trades[0].Net);
    }

    [Fact]
    public void SameDayStopIsNotHiddenByALaterRecovery()
    {
        var r = Replay([Price(26, 10, 11, 6, 8), Price(26, 8, 25, 8, 24, 16)]);
        Assert.Equal("Stop", r.Trades[0].Outcome);
        Assert.True(r.Trades[0].Net < 0);
    }

    [Fact]
    public void InvalidCostOrRiskParametersAreRejected()
    {
        Assert.Throws<ArgumentException>(() => Replay([], new(StopFraction: 1)));
        Assert.Throws<ArgumentException>(() => Replay([], new(Friction: -.1m)));
    }

    [Fact]
    public void ScenarioIsSymmetricDirectionalAndLabelsItsAssumptions()
    {
        var call = SwingPremiumScenario.Calculate(100, 100, 10, 60, true)!;
        var put = SwingPremiumScenario.Calculate(100, 100, 10, 60, false)!;
        Assert.True(call.SpotForTriple > call.SpotForDouble);
        Assert.True(call.SpotForDoubleAfterVolatilityDrop > call.SpotForDouble);
        Assert.True(put.SpotForTriple < put.SpotForDouble);
        Assert.Contains("not quoted IV", call.Assumptions, StringComparison.Ordinal);
        Assert.Null(SwingPremiumScenario.Calculate(100, 90, 5, 60, true));
    }

    [Fact]
    public void FallingMarketCreatesAPutCandidateWithoutReversingTheTradeSide()
    {
        var history = Enumerable.Range(0, 25).Select(i => Day(i)).Append(Day(25, 90)).ToArray();
        var c = Contract() with { Right = "PE", Strike = 90 };
        var result = SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), history, [Snapshot() with { Contract = c }]);
        Assert.Equal("PE", result.Signal!.Right);
        Assert.Equal("PE", Assert.Single(result.Candidates).Contract.Right);
        Assert.True(result.Signal.Invalidation > result.Signal.Spot);
    }

    [Fact]
    public void ExpiryAndExactMarketIdentityAreNotInferredFromAnotherContract()
    {
        Assert.Throws<ArgumentException>(() => SwingOpportunityScanner.ValidateContract(Contract() with { Exchange = "BSE" }));
        var expired = Snapshot() with { Contract = Contract() with { Expiry = Start.AddDays(26) } };
        Assert.Empty(SwingOpportunityScanner.Scan("NIFTY", Start.AddDays(25), History(), [expired]).Candidates);
    }

    [Fact]
    public void MissingCloseCannotBeBookedAsATimeExit()
    {
        var result = Replay([Price(26, 10, 11, 9, 10)], new(MaximumSessions: 1));
        Assert.Equal("MissingTimeExit", Assert.Single(result.Trades).Outcome);
        Assert.Equal(0, result.ClosedNet);
    }

    [Fact]
    public void HourlyContextIgnoresTheUnfinishedAndFutureHours()
    {
        var date = Start.AddDays(25);
        var hours = Enumerable.Range(0, 15).Select(i => new SwingPriceBar(
            new DateTimeOffset(date.AddDays(-2 + i / 6).ToDateTime(new TimeOnly(9 + i % 6, 15)), TimeSpan.FromHours(5.5)),
            100 + i, 102 + i, 99 + i, 101 + i, 0, 60)).ToArray();
        var first = SwingOpportunityScanner.Scan("NIFTY", date, History(), [Snapshot()], hours);
        var future = new SwingPriceBar(new DateTimeOffset(date.ToDateTime(new TimeOnly(15, 15)), TimeSpan.FromHours(5.5)), 1, 2, 1, 1, 0, 60);
        var second = SwingOpportunityScanner.Scan("NIFTY", date, History(), [Snapshot()], hours.Append(future).ToArray());
        Assert.Equal("Aligned", first.HourlyContext);
        Assert.Equal(first.HourlyContext, second.HourlyContext);
    }

    [Theory]
    [InlineData("BANKNIFTY")]
    [InlineData("SENSEX")]
    public void DelayedSwingWaitsForAffordableOpenWithoutUsingEarlierCandleLow(string market)
    {
        var prices = new[] { Price(26, 10, 14, 9, 13), Price(26, 13, 14, 12, 13, 20),
            Price(27, 10, 11, 9.8m, 10), Price(28, 12, 23, 12, 22) };
        var result = Replay(prices, new(Friction: .01m, EntryDelayMinutes: 5), marketName: market);
        var trade = Assert.Single(result.Trades);
        Assert.Equal(Price(27, 10, 11, 9, 10).At, trade.Entered);
        Assert.Equal(10.1m, trade.Entry);
        Assert.Equal("Target", trade.Outcome);
        Assert.Equal(2, trade.EntryReceipt!.EntrySessionOrdinal);
        Assert.Equal(10.2m, trade.EntryReceipt.MaximumQuotedPremium);
        Assert.Contains(result.Skipped, s => s.Contains("no stacking", StringComparison.Ordinal));
    }

    [Fact]
    public void PendingEntryExpiresAndDoesNotResetItsReferenceToMoreExpensiveQuotes()
    {
        var result = Replay([Price(26, 10, 14, 9, 13), Price(26, 13, 14, 12, 13, 20),
            Price(27, 14, 15, 13, 14), Price(28, 15, 16, 14, 15)],
            new(Friction: .01m, EntryDelayMinutes: 5), marketName: "BANKNIFTY");
        var trade = Assert.Single(result.Trades);
        Assert.Equal("PendingExpired", trade.Outcome);
        Assert.Equal(Start.AddDays(28), trade.ReservedThrough);
        Assert.Equal(0, result.ClosedNet);
        Assert.Equal(0, result.PeakPremiumCapital);
    }

    [Fact]
    public void CompletedDailyInvalidationCancelsBeforeCheapNextDayEntry()
    {
        var days = History().Concat([Day(26, 98), Day(27, 101), Day(28, 102)]).ToArray();
        var result = Replay([Price(26, 10, 14, 9, 13), Price(26, 13, 14, 12, 13, 20), Price(27, 8, 9, 7, 8)],
            new(Friction: .01m, EntryDelayMinutes: 5), marketName: "SENSEX", marketDays: days);
        Assert.Equal("SetupInvalidated", result.Trades[0].Outcome);
        Assert.Equal(0, result.Trades[0].Capital);
    }

    [Fact]
    public void NiftyDoesNotReceiveTheNewPendingEntryPolicy()
    {
        Assert.Null(SwingEntryAdmission.PlanFor("NIFTY"));
        var prices = new[] { Price(26, 10, 14, 9, 13), Price(26, 13, 14, 12, 13, 20), Price(27, 8, 9, 7, 8) };
        var before = Replay(prices, new(EntryDelayMinutes: 5, EntryTiming: SwingEntryTiming.ImmediateBenchmark));
        var after = Replay(prices, new(EntryDelayMinutes: 5));
        Assert.Equal(before.ClosedNet, after.ClosedNet);
        Assert.Equal(before.Trades.Select(t => (t.Entry, t.Exit, t.Entered, t.Exited)), after.Trades.Select(t => (t.Entry, t.Exit, t.Entered, t.Exited)));
    }

    [Fact]
    public void PendingAdmissionCapsQuotedPriceAndMirrorsPutInvalidation()
    {
        var plan = SwingEntryAdmission.PlanFor("BANKNIFTY")!;
        Assert.True(SwingEntryAdmission.Allows(plan, 100, 102));
        Assert.False(SwingEntryAdmission.Allows(plan, 100, 102.01m));
        var put = new SwingSignal("BANKNIFTY", Start, "PE", "RangeEscape", 100, 105, 5, 110, null);
        Assert.True(SwingEntryAdmission.Invalidated(put, 110));
        Assert.False(SwingEntryAdmission.Invalidated(put, 109));
    }

    [Fact]
    public void PendingPolicyRefusesCoarseOrMissingOpeningReference()
    {
        var result = Replay([Price(26, 10, 12, 9, 11) with { IntervalMinutes = 30 }], marketName: "BANKNIFTY");
        Assert.Equal("EntryUnavailable", result.Trades[0].Outcome);
        Assert.Equal(0, result.ClosedNet);
    }

    [Fact]
    public void PriceWaitDoesNotAdmitAnOriginallyIlliquidDecisionWindow()
    {
        var late = Price(26, 9, 10, 8, 9) with { At = new DateTimeOffset(Start.AddDays(26).ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(5.5)) };
        var result = Replay([Price(26, 10, 11, 9, 10), late], new(EntryDelayMinutes: 5), marketName: "BANKNIFTY");
        Assert.Equal("EntryUnavailable", result.Trades[0].Outcome);
        Assert.Null(result.Trades[0].ReservedThrough);
    }

    [Fact]
    public void BankCheaperEntryCannotLowerTheDecisionStopOrExtendItsLoss()
    {
        var prices = new[] { Price(26, 10, 14, 9, 13), Price(26, 13, 14, 12, 13, 20),
            Price(27, 10, 11, 9, 9.5m), Price(28, 12, 23, 12, 22) };
        var result = Replay(prices, new(Friction: .01m, EntryDelayMinutes: 5), marketName: "BANKNIFTY");
        var trade = result.Trades[0];
        Assert.Equal("Stop", trade.Outcome);
        Assert.Equal(9.191m, trade.EntryReceipt!.DecisionStopFloor);
        Assert.Equal(9.191m * .99m, trade.Exit);
        Assert.Equal(Price(27, 10, 11, 9, 9.5m).At, trade.Exited);
    }

    [Fact]
    public void BankPendingPlanCannotReappearAfterAnEarlierSessionBrokeItsStop()
    {
        var prices = new[] { Price(26, 10, 14, 9, 13), Price(26, 13, 14, 8, 13, 20),
            Price(27, 10, 11, 9.8m, 10), Price(28, 12, 23, 12, 22) };
        var result = Replay(prices, new(Friction: .01m, EntryDelayMinutes: 5), marketName: "BANKNIFTY");
        Assert.Equal("SetupInvalidated", result.Trades[0].Outcome);
        Assert.Equal(0, result.Trades[0].Capital);
    }
}
