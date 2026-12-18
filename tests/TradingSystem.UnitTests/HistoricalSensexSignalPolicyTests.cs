using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class HistoricalSensexSignalPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 4, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 11, 4);
    private static readonly int[] RepeatedAndBackwardMinutes = [31, 16, 30, 31, 12, 31];
    private static readonly NiftyOptionContractCandidate Contract = new(Guid.Empty,
        "SENSEX73000CE", InstrumentType.CallOption, Date.AddDays(8), 73000m, 20, .05m);

    [Fact]
    public void DeferredAdmissionUsesSharedSensexPlanAndALaterTwoSidedQuote()
    {
        var policy = Policy();
        var context = Context();
        var pending = new HistoricalReplayCandidate(Contract.TradingSymbol, Start,
            "Sensex directional pullback participation", .8m, 100)
        { RequiresDeferredQuoteAdmission = true, DeferredSensexProfessionalContext = context };
        var quote = new HistoricalReplayQuote(Contract.TradingSymbol, Start.AddSeconds(2), 100m)
            { BidPrice = 99.5m, OfferPrice = 100m, Volume = 1000, OpenInterest = 5000m };
        var frame = new HistoricalReplayPortfolioFrame(new(quote.AvailableAtUtc, [],
            new Dictionary<string, HistoricalReplayQuote>()), null, []);
        Assert.Null(policy.AssessDeferredEntry(frame, pending, quote with { AvailableAtUtc = Start }));
        Assert.Null(policy.AssessDeferredEntry(frame, pending, quote with { BidPrice = null }));
        var admitted = Assert.IsType<HistoricalReplayCandidate>(policy.AssessDeferredEntry(frame, pending, quote));
        var original = SensexOptionAdmissionPolicy.Evaluate(new(new GrowwQuote(100m, null,
            99.5m, null, 100m, null, 1000m, 5000m, null), 10m, .05m, 20, context));
        Assert.Equal(original.Stop, admitted.PlannedStopPrice);
        Assert.Equal(original.Target, admitted.PlannedTargetPrice);
        Assert.Equal(100, admitted.Quantity);
        Assert.False(admitted.RequiresDeferredQuoteAdmission);
    }

    [Fact]
    public void OldMomentumWithoutAHeldLevelCannotPassDiscovery()
    {
        Assert.Empty(Policy().Evaluate(Frame(Session(), 31)));
    }

    [Fact]
    public void HeldLevelStillNeedsRoomBelowAMatureHigh()
    {
        var nearHigh = Session(true).Select(b => b.OpenTimeUtc == Start.AddMinutes(27)
            ? b with { High = 73010.15m } : b).ToArray();
        Assert.Empty(Policy().Evaluate(Frame(nearHigh, 31)));
    }

    [Fact]
    public void RealSensexSetupCanPassDiscoveryAdmissionAndLaterModeledExit()
    {
        var bars = Session(true);
        var signalAt = Start.AddMinutes(31);
        var policy = Policy();
        var frame = new HistoricalReplayPortfolioFrame(new(signalAt, bars,
            new Dictionary<string, HistoricalReplayQuote>()), null, []);
        var decision = policy.EvaluateDetailed(frame);
        Assert.True(decision.Candidates.Count == 1, decision.Outcome);
        var candidate = Assert.Single(decision.Candidates);
        Assert.Equal(SensexLevelEntryPolicy.Pullback, candidate.Strategy);
        Assert.Equal(Direction.Buy, candidate.UnderlyingDirection);
        Assert.Equal(Contract.TradingSymbol, candidate.Symbol);
        var positionPolicy = new HistoricalMarketOptionPositionPolicy(policy, "sensex", "SENSEX",
            new(new TimeOnly(15, 15), true, false, false, .55m, 3, true, .8m, 90, 5, 60), [Contract]);
        HistoricalReplayQuote Quote(int second, decimal price) =>
            new(Contract.TradingSymbol, signalAt.AddSeconds(second), price)
                { BidPrice = price - .5m, OfferPrice = price, Volume = 1000, OpenInterest = 5000m };
        var result = HistoricalPortfolioReplay.Run(bars,
            [Quote(2, 100m), Quote(4, 100m), Quote(8, 120m), Quote(10, 119m)],
            positionPolicy, new(.1m, .1m, 0m, 0m, 30, 0), signalAt,
            signalAt.AddMinutes(1), exchangeCode: "BSE");
        var fill = Assert.Single(result.Trades);
        Assert.Equal(signalAt.AddSeconds(4), fill.EntryAtUtc);
        Assert.Equal(signalAt.AddSeconds(10), fill.ExitAtUtc);
        Assert.Equal(118.5m, fill.ExitPrice);
        Assert.Equal("BSE", fill.ExchangeCode);
        Assert.True(fill.Costs > 0m);
        Assert.Equal(0, result.MissingExitQuoteCount);
    }

    [Fact]
    public void FutureFuturesEvidenceCannotMakeAnEarlierFrameEligible()
    {
        var now = Start.AddMinutes(20);
        var bars = Session().Where(value => value.Symbol == "SENSEX" ||
            value.AvailableAtUtc > now).ToArray();
        var frame = new HistoricalReplayPortfolioFrame(new(now, bars,
            new Dictionary<string, HistoricalReplayQuote>()), null, []);
        Assert.Empty(Policy().Evaluate(frame));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HeldLevelReachesOptionAdmissionOnEitherSideWithoutFuturesCredit(bool call)
    {
        var contract = call ? Contract : Contract with
        {
            TradingSymbol = "SENSEX73000PE", Type = InstrumentType.PutOption
        };
        var signalAt = Start.AddMinutes(31);
        var bars = Session(true).Select(b => call ? b : b with
        {
            Open = 146000m - b.Open, Close = 146000m - b.Close,
            High = 146000m - b.Low, Low = 146000m - b.High
        }).ToArray();
        var spot = bars.Where(b => b.Symbol == "SENSEX").ToArray();
        var futures = bars.Where(b => b.Symbol == "SENSEX-FUT").ToArray();
        var policy = new HistoricalSensexSignalPolicy(Guid.NewGuid(), Date, "SENSEX-FUT",
            new(new(9, 15), new(15, 0), new(15, 15), 5, 60, 10m, 90), [contract]);
        var ready = Assert.Single(policy.Evaluate(Frame(bars, 31)));
        Assert.Equal(1m, ready.DeferredSensexProfessionalContext!.RelativeVolume);
        foreach (var history in new HistoricalReplayBar[][]
        {
            [], futures[..^1], futures[..^2], [.. futures[..^1], futures[^1] with { Volume = 0 }],
            [futures[^1]], [futures[^1] with { OpenTimeUtc = signalAt }]
        })
        {
            var decision = policy.EvaluateDetailed(Frame([.. spot, .. history], 31));
            Assert.True(decision.Candidates.Count == 1, decision.Outcome);
            var pending = decision.Candidates[0];
            Assert.Equal(contract.TradingSymbol, pending.Symbol);
            Assert.Equal(SensexLevelEntryPolicy.Pullback, pending.Strategy);
            Assert.Equal(0m, pending.DeferredSensexProfessionalContext!.RelativeVolume);
            Assert.Equal(ready.EntryOpportunity, pending.EntryOpportunity);
            var quote = new HistoricalReplayQuote(contract.TradingSymbol, signalAt.AddSeconds(2), 100m)
                { BidPrice = 99.5m, OfferPrice = 100m, Volume = 1000, OpenInterest = 5000m };
            var frame = new HistoricalReplayPortfolioFrame(new(quote.AvailableAtUtc, spot,
                new Dictionary<string, HistoricalReplayQuote>()), null, []);
            Assert.Null(policy.AssessDeferredEntry(frame, pending, quote with { BidPrice = null }));
            var admitted = Assert.IsType<HistoricalReplayCandidate>(policy.AssessDeferredEntry(frame, pending, quote));
            Assert.Equal(90m, admitted.PlannedStopPrice);
            Assert.Equal(110m, admitted.PlannedTargetPrice);
        }
        Assert.Empty(policy.Evaluate(Frame(spot, 32)));
        Assert.Empty(policy.Evaluate(Frame(spot.Where(b => b.OpenTimeUtc != Start.AddMinutes(26)).ToArray(), 31)));
    }

    [Fact]
    public void LateFuturesDoNotCreateAnotherEntryForTheSameIndexCandle()
    {
        var policy = Policy();
        var all = Session(true);
        var now = Start.AddMinutes(31);
        HistoricalReplayPortfolioFrame At(HistoricalReplayBar[] history, DateTimeOffset at) =>
            new(new(at, history, new Dictionary<string, HistoricalReplayQuote>())
            {
                ObservedEvaluation = new([new("SENSEX", "regular", at, Guid.NewGuid())])
            }, null, []);
        Assert.Single(policy.Evaluate(At(all.Where(b => b.Symbol == "SENSEX").ToArray(), now)));
        Assert.Equal("AlreadyEvaluated", policy.EvaluateDetailed(At(all, now.AddSeconds(3))).Outcome);
    }

    [Fact]
    public void IncrementalRepeatedAndBackwardFramesMatchFreshReconstruction()
    {
        var policy = Policy();
        var bars = Session();
        foreach (var minute in Enumerable.Range(12, 20).Concat(RepeatedAndBackwardMinutes))
            AssertSameDecision(Policy().EvaluateDetailed(Frame(bars, minute)), policy.EvaluateDetailed(Frame(bars, minute)));
    }

    [Theory]
    [InlineData("spot")]
    [InlineData("volume")]
    [InlineData("removed-spot")]
    [InlineData("late-volume")]
    public void CorrectedOrLateHistoricalInputsInvalidateThesisPrefix(string correction)
    {
        var policy = Policy();
        var original = Session();
        var changed = original.Select(bar => correction switch
        {
            "spot" when bar.Symbol == "SENSEX" && bar.OpenTimeUtc == Start.AddMinutes(15) =>
                bar with { High = bar.High + 25m, Close = bar.Close + 20m },
            "volume" when bar.Symbol == "SENSEX-FUT" && bar.OpenTimeUtc == Start.AddMinutes(15) =>
                bar with { Volume = 100_000 },
            _ => bar
        }).Where(bar => correction != "removed-spot" || bar.Symbol != "SENSEX" ||
            bar.OpenTimeUtc != Start.AddMinutes(15)).ToArray();
        var initial = correction == "late-volume"
            ? original.Where(bar => bar.Symbol != "SENSEX-FUT" || bar.OpenTimeUtc != Start.AddMinutes(15)).ToArray()
            : original;
        policy.EvaluateDetailed(Frame(initial, 30));
        AssertSameDecision(Policy().EvaluateDetailed(Frame(changed, 31)), policy.EvaluateDetailed(Frame(changed, 31)));
        AssertSameDecision(Policy().EvaluateDetailed(Frame(original, 31)), policy.EvaluateDetailed(Frame(original, 31)));
    }

    [Fact]
    public void ConcurrentFramesDoNotShareAnUnqualifiedThesis()
    {
        var policy = Policy();
        var bars = Session();
        Parallel.For(12, 32, minute =>
            AssertSameDecision(Policy().EvaluateDetailed(Frame(bars, minute)), policy.EvaluateDetailed(Frame(bars, minute))));
    }

    private static HistoricalReplayPortfolioFrame Frame(HistoricalReplayBar[] bars, int minute) =>
        new(new(Start.AddMinutes(minute), bars, new Dictionary<string, HistoricalReplayQuote>()), null, []);

    private static void AssertSameDecision(HistoricalSensexSignalDecision expected, HistoricalSensexSignalDecision actual) =>
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(actual));

    private static HistoricalSensexSignalPolicy Policy() => new(Guid.NewGuid(), Date,
        "SENSEX-FUT", new(new TimeOnly(9, 15), new TimeOnly(15, 0), new TimeOnly(15, 15),
            5, 60, 10m, 90), [Contract]);
    private static ProfessionalTradeAssessmentInput Context() => new("sensex",
        ProfessionalTradeRegime.Directional, .8m, 1m, 2m, null, null, null,
        8, null, null, 0m, false, 0, true);
    private static HistoricalReplayBar[] Session(bool heldLevel = false)
    {
        var spot = Enumerable.Range(0, 27).Select(index =>
        {
            var open = 73000m + index * .35m;
            return new HistoricalReplayBar(Start.AddMinutes(index), 60,
                open, open + .395m, open - .15m, open + .245m) { Symbol = "SENSEX" };
        }).Concat((heldLevel ? new[]
        {
            new HistoricalReplayBar(Start.AddMinutes(27), 60, 73009.65m, 73011.15m, 73009.55m, 73010.07m),
            new HistoricalReplayBar(Start.AddMinutes(28), 60, 73010.07m, 73010.11m, 73009.73m, 73009.87m),
            new HistoricalReplayBar(Start.AddMinutes(29), 60, 73009.87m, 73009.88m, 73009.48m, 73009.55m),
            new HistoricalReplayBar(Start.AddMinutes(30), 60, 73009.55m, 73009.83m, 73009.53m, 73009.80m)
        } : new[]
        {
            new HistoricalReplayBar(Start.AddMinutes(27), 60, 73009.30m, 73009.45m, 73007.50m, 73007.70m),
            new HistoricalReplayBar(Start.AddMinutes(28), 60, 73007.70m, 73008.10m, 73007.50m, 73007.95m),
            new HistoricalReplayBar(Start.AddMinutes(29), 60, 73007.95m, 73008.10m, 73007.55m, 73007.80m),
            new HistoricalReplayBar(Start.AddMinutes(30), 60, 73007.80m, 73008.80m, 73007.65m, 73008.65m)
        }).Select(value => value with { Symbol = "SENSEX" })).ToArray();
        return spot.Concat(spot.Select(value => value with { Symbol = "SENSEX-FUT", Volume = 100 }))
            .Append(new HistoricalReplayBar(Start.AddDays(-1), 60, 72900m, 72950m, 72880m, 72920m)
                { Symbol = "SENSEX" }).ToArray();
    }
}
