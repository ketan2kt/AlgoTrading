using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class PriceActionStrategyTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 13, 5, 30, 0, TimeSpan.Zero);

    [Fact]
    public void BroaderNiftyTrialAdmitsLowerScoreSingleSignalButStillRejectsDisagreement()
    {
        var context = Context() with
        {
            MarketStructure = new(MarketStructureDirection.Bullish, .6m, 103m, 99m, 3)
        };
        var strategy = new CompositeTradingStrategy([new StubStrategy("ema-pullback-continuation", .60m)]);
        Assert.Null(strategy.Evaluate(context));
        Assert.NotNull(strategy.Evaluate(context with { RelaxedNiftyEntries = true }));
        var opposed = new CompositeTradingStrategy([
            new StubStrategy("ema-pullback-continuation", .60m),
            new StubStrategy("vwap-trend-pullback", .65m, Direction.Sell)]);
        Assert.Null(opposed.Evaluate(context with { RelaxedNiftyEntries = true }));
    }

    [Fact]
    public void BroaderNiftyTrialAllowsTechnicalContinuationDespiteLaggingRegime()
    {
        var context = Context() with { RegimeTradingPermitted = false, RegimeBias = Direction.Sell };
        var strategy = new EmaPullbackContinuationStrategy(new());
        Assert.Null(strategy.Evaluate(context));
        Assert.NotNull(strategy.Evaluate(context with { RelaxedNiftyEntries = true }));
        Assert.Null(strategy.Evaluate(context with
            { RelaxedNiftyEntries = true, DataTradingPermitted = false }));
    }

    [Fact]
    public void OpeningRangeRetestSignalsWithoutHighRelativeVolume()
    {
        var strategy = new OpeningRangeRetestStrategy(new());
        var context = Context() with
        {
            CurrentPrice = 102.4m,
            RelativeVolume = 0.40m,
            RecentCandles =
            [
                Bar(100m, 101.8m, 99.8m, 101.5m),
                Bar(101.5m, 102.2m, 101.2m, 102m),
                Bar(102m, 102.1m, 100.9m, 101.2m),
                Bar(101.2m, 102.5m, 101.1m, 102.4m)
            ]
        };

        var result = strategy.EvaluateDetailed(context);

        Assert.NotNull(result.Signal);
        Assert.Equal(Direction.Buy, result.Signal.Direction);
        Assert.Equal("opening-range-retest", result.Signal.StrategyId);
        Assert.True(result.Signal.Confidence >= 0.55m);
    }

    [Fact]
    public void VwapPullbackSignalsOnConfirmedBearishContinuation()
    {
        var strategy = new VwapTrendPullbackStrategy(new());
        var context = Context() with
        {
            CurrentPrice = 98.5m,
            Vwap = 100m,
            FastEma = 99m,
            SlowEma = 100.5m,
            RegimeBias = Direction.Sell,
            RecentCandles =
            [
                Bar(101m, 101.2m, 100m, 100.2m),
                Bar(100.2m, 100.4m, 99.4m, 99.6m),
                Bar(99.5m, 100.1m, 99.3m, 99.7m),
                Bar(99.6m, 99.7m, 98.3m, 98.5m)
            ]
        };

        var signal = strategy.Evaluate(context);

        Assert.NotNull(signal);
        Assert.Equal(Direction.Sell, signal.Direction);
        Assert.True(signal.ProposedStopLoss > signal.ProposedEntry);
    }

    [Fact]
    public void CompositeSelectsHighestConfidenceQualifiedSetup()
    {
        var lower = new StubStrategy("lower", 0.60m);
        var higher = new StubStrategy("higher", 0.82m);
        var portfolio = new CompositeTradingStrategy([lower, higher]);

        var signal = portfolio.Evaluate(Context());

        Assert.NotNull(signal);
        Assert.Equal("higher", signal.StrategyId);
        Assert.Contains(signal.SupportingReasons, reason => reason.Contains("Directional consensus"));
    }

    [Fact]
    public void CompositeRejectsAnUnconfirmedSingleStrategySetup()
    {
        var result = new CompositeTradingStrategy([new StubStrategy("only", 0.82m)])
            .EvaluateDetailed(Context());

        Assert.Null(result.Signal);
        Assert.Contains(result.FailedConditions, reason => reason.Contains("two-strategy"));
    }

    [Fact]
    public void CompositeRoutesStrongKnownSingleSignalToExplorationLane()
    {
        var context = Context() with
        {
            MarketStructure = new(MarketStructureDirection.Bullish, 0.7m, 103m, 99m, 3)
        };
        var result = new CompositeTradingStrategy([
            new StubStrategy("vwap-trend-pullback", 0.64m)])
            .EvaluateDetailed(context);

        Assert.NotNull(result.Signal);
        Assert.Equal("exploration-vwap-trend-pullback", result.Signal.StrategyId);
        Assert.Contains(result.Signal.SupportingReasons,
            reason => reason.Contains("Exploration lane"));
    }

    [Fact]
    public void CompositeRejectsExplorationSignalBelowConfidenceFloor()
    {
        var context = Context() with
        {
            MarketStructure = new(MarketStructureDirection.Bullish, 0.7m, 103m, 99m, 3)
        };
        var result = new CompositeTradingStrategy([
            new StubStrategy("vwap-trend-pullback", 0.61m)])
            .EvaluateDetailed(context);

        Assert.Null(result.Signal);
    }

    [Fact]
    public void CompositeAllowsStrongAlignedMomentumWithoutSecondStrategy()
    {
        var context = Context() with
        {
            RegimeBias = Direction.Sell,
            MarketStructure = new(MarketStructureDirection.Bearish, 0.8m, 103m, 98m, 4)
        };
        var result = new CompositeTradingStrategy([
            new StubStrategy("momentum-expansion", 0.82m, Direction.Sell)])
            .EvaluateDetailed(context);

        Assert.NotNull(result.Signal);
        Assert.Contains(result.Signal.SupportingReasons,
            reason => reason.Contains("strong single-signal"));
    }

    [Fact]
    public void CompositeRejectsConflictingDirections()
    {
        var result = new CompositeTradingStrategy([
            new StubStrategy("bull", 0.82m), new StubStrategy("bear", 0.80m, Direction.Sell)])
            .EvaluateDetailed(Context());

        Assert.Null(result.Signal);
        Assert.Contains(result.FailedConditions, reason => reason.Contains("disagree"));
    }

    [Fact]
    public void ExplorationProfileDoesNotApplyPortfolioOrStrategyDailyCeilings()
    {
        var strategy = new OpeningRangeRetestStrategy(new()
        {
            EnforceDailyTradeLimits = false,
            MaximumTradesPerDay = 1,
            MaximumTradesPerStrategyPerDay = 1
        });
        var context = Context() with
        {
            CurrentPrice = 102.4m,
            TradesToday = 30,
            TradesByStrategyToday = new Dictionary<string, int>
            {
                ["opening-range-retest"] = 30
            },
            RecentCandles =
            [
                Bar(100m, 101.8m, 99.8m, 101.5m),
                Bar(101.5m, 102.2m, 101.2m, 102m),
                Bar(102m, 102.1m, 100.9m, 101.2m),
                Bar(101.2m, 102.5m, 101.1m, 102.4m)
            ]
        };

        Assert.NotNull(strategy.Evaluate(context));
    }

    [Fact]
    public void EmaPullbackSignalsAfterTrendResumes()
    {
        var context = Context() with
        {
            CurrentPrice = 102.5m,
            FastEma = 101.5m,
            SlowEma = 101m,
            RecentCandles =
            [
                Bar(100m, 101m, 99.8m, 100.8m), Bar(100.8m, 101.4m, 100.6m, 101.2m),
                Bar(101.2m, 101.8m, 101m, 101.6m), Bar(101.6m, 102m, 101.4m, 101.8m),
                Bar(101.8m, 102.1m, 101.5m, 101.9m), Bar(101.9m, 102.2m, 101.6m, 102m),
                Bar(102m, 102.1m, 101.3m, 101.6m), Bar(101.6m, 102.6m, 101.5m, 102.5m)
            ],
            MarketStructure = new(MarketStructureDirection.Bullish, 0.8m, 102.6m, 101m, 6)
        };

        var signal = new EmaPullbackContinuationStrategy(new()).Evaluate(context);

        Assert.NotNull(signal);
        Assert.Equal(Direction.Buy, signal.Direction);
    }

    [Fact]
    public void RangeRetestSignalsAfterConsolidationBreakout()
    {
        var context = Context() with
        {
            CurrentPrice = 102m,
            RecentCandles =
            [
                Bar(100m, 101m, 99.8m, 100.4m), Bar(100.4m, 101m, 100m, 100.7m),
                Bar(100.7m, 101m, 100.1m, 100.5m), Bar(100.5m, 100.9m, 100m, 100.6m),
                Bar(100.6m, 101m, 100.2m, 100.8m), Bar(100.8m, 101m, 100.3m, 100.9m),
                Bar(101.1m, 101.5m, 100.95m, 101.3m), Bar(101.3m, 102.1m, 101.2m, 102m)
            ]
        };

        Assert.NotNull(new RangeBreakoutRetestStrategy(new()).Evaluate(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NiftyRotatingRangeNeedsEscapeButOtherMarketsKeepExistingPattern(bool sell)
    {
        var start = Now.AddMinutes(-20);
        var bars = Enumerable.Range(0, 18).Select(i => new StrategyPriceBar(start.AddMinutes(i),
            i % 2 == 0 ? 100m : 101m, i == 5 ? 103m : 102m, 99.5m,
            i % 2 == 0 ? 101m : 100m)).Concat([
                new(start.AddMinutes(18), 101.8m, 102.4m, 101.75m, 102.2m),
                new StrategyPriceBar(start.AddMinutes(19), 102.2m, 102.8m, 102.1m, 102.7m)]).ToArray();
        if (sell) bars = bars.Select(b => b with { Open = 200m-b.Open, High = 200m-b.Low,
            Low = 200m-b.High, Close = 200m-b.Close }).ToArray();
        var context = Context() with { RecentCandles = bars, CurrentPrice = bars[^1].Close,
            RegimeBias = sell ? Direction.Sell : Direction.Buy,
            Regime = sell ? MarketRegime.WeakBearishTrend : MarketRegime.WeakBullishTrend,
            Vwap = 100m, FastEma = sell ? 99m : 101m, SlowEma = 100m };
        var strategy = new RangeBreakoutRetestStrategy(new());
        Assert.NotNull(strategy.Evaluate(context)); // Sensex/non-Nifty route is unchanged.
        var blocked = strategy.EvaluateDetailed(context with { RelaxedNiftyEntries = true });
        Assert.Null(blocked.Signal);
        Assert.Contains(blocked.FailedConditions, reason => reason.Contains("rotating five-minute", StringComparison.Ordinal));
        var breakout = sell ? 96.5m : 103.5m;
        bars[^1] = bars[^1] with { Close = breakout, High = sell ? bars[^1].High : breakout,
            Low = sell ? breakout : bars[^1].Low };
        Assert.NotNull(strategy.Evaluate(context with { RelaxedNiftyEntries = true,
            RecentCandles = bars, CurrentPrice = breakout }));
        var extended = sell ? 94.5m : 105.5m;
        bars[^1] = bars[^1] with { Close = extended, High = sell ? bars[^1].High : extended,
            Low = sell ? extended : bars[^1].Low };
        Assert.Null(strategy.Evaluate(context with { RelaxedNiftyEntries = true,
            RecentCandles = bars, CurrentPrice = extended }));
    }

    [Fact]
    public void VwapRejectionSignalsAfterConfirmedReclaim()
    {
        var context = Context() with
        {
            CurrentPrice = 101.4m,
            Vwap = 100m,
            RecentCandles =
            [
                Bar(99.8m, 100.2m, 99.5m, 100.1m), Bar(100.1m, 100.5m, 99.8m, 100.3m),
                Bar(100.3m, 100.4m, 99.7m, 100.1m), Bar(100.1m, 101.5m, 100m, 101.4m)
            ],
            MarketStructure = new(MarketStructureDirection.Bullish, 0.7m, 101m, 99.5m, 3)
        };

        Assert.NotNull(new VwapRejectionReversalStrategy(new()).Evaluate(context));
    }

    [Fact]
    public void VwapRejectionDoesNotTradeAgainstUnconfirmedRangeStructure()
    {
        var context = Context() with
        {
            CurrentPrice = 101.4m,
            Vwap = 100m,
            RecentCandles =
            [
                Bar(99.8m, 100.2m, 99.5m, 100.1m), Bar(100.1m, 100.5m, 99.8m, 100.3m),
                Bar(100.3m, 100.4m, 99.7m, 100.1m), Bar(100.1m, 101.5m, 100m, 101.4m)
            ],
            MarketStructure = new(MarketStructureDirection.Range, 0.7m, 101m, 99.5m, 3)
        };

        var result = new VwapRejectionReversalStrategy(new()).EvaluateDetailed(context);

        Assert.Null(result.Signal);
        Assert.Contains(result.FailedConditions, reason => reason.Contains("directional market structure"));
    }

    [Fact]
    public void MomentumExpansionSignalsOnStructuralClose()
    {
        var context = Context() with
        {
            CurrentPrice = 103m,
            RecentCandles =
            [
                Bar(100m, 100.5m, 99.8m, 100.3m), Bar(100.3m, 100.8m, 100.1m, 100.6m),
                Bar(100.6m, 101m, 100.3m, 100.8m), Bar(100.8m, 101.2m, 100.5m, 101m),
                Bar(101m, 101.4m, 100.8m, 101.2m), Bar(101.2m, 103.2m, 101m, 103m)
            ],
            MarketStructure = new(MarketStructureDirection.Bullish, 0.8m, 103.2m, 100.5m, 5)
        };

        Assert.NotNull(new MomentumExpansionStrategy(new()).Evaluate(context));
    }

    [Fact]
    public void MomentumExpansionCanOverrideLaggingRegimeWithPenalty()
    {
        var context = Context() with
        {
            CurrentPrice = 103m,
            RegimeBias = Direction.Sell,
            RegimeTradingPermitted = false,
            RecentCandles =
            [
                Bar(100m, 100.5m, 99.8m, 100.3m), Bar(100.3m, 100.8m, 100.1m, 100.6m),
                Bar(100.6m, 101m, 100.3m, 100.8m), Bar(100.8m, 101.2m, 100.5m, 101m),
                Bar(101m, 101.4m, 100.8m, 101.2m), Bar(101.2m, 103.2m, 101m, 103m)
            ],
            MarketStructure = new(MarketStructureDirection.Bullish, 0.8m, 103.2m, 100.5m, 5)
        };

        var signal = new MomentumExpansionStrategy(new()).Evaluate(context);

        Assert.NotNull(signal);
        Assert.Contains(signal.SupportingReasons, reason => reason.Contains("lagging regime"));
    }

    private static StrategyEvaluationContext Context() => new(Guid.NewGuid(), Now, 102m,
        101m, 99m, 0.8m, MarketRegime.WeakBullishTrend, Direction.Buy, 0.65m,
        true, true, null, 0)
    {
        Vwap = 100m,
        FastEma = 101m,
        SlowEma = 100m,
        AtrPercent = 0.5m,
        RecentCandles =
        [
            Bar(100m, 101m, 99.8m, 100.8m), Bar(100.8m, 101.5m, 100.5m, 101.2m),
            Bar(101.2m, 101.4m, 100.8m, 101m), Bar(101m, 102.2m, 100.9m, 102m)
        ]
    };

    private static StrategyPriceBar Bar(decimal open, decimal high, decimal low, decimal close) =>
        new(Now, open, high, low, close);

    private sealed class StubStrategy(string id, decimal confidence, Direction direction = Direction.Buy) : ITradingStrategy
    {
        public string StrategyId => id;
        public string Version => "1";
        public StrategySignal? Evaluate(StrategyEvaluationContext context) => EvaluateDetailed(context).Signal;
        public StrategyEvaluationResult EvaluateDetailed(StrategyEvaluationContext context) =>
            new(new StrategySignal(Guid.NewGuid(), id, Version, context.InstrumentId, direction,
                SignalEntryType.Market, 100m, 99m, 102m, 2m, confidence, context.Regime,
                [], [], context.ObservedAtUtc, context.ObservedAtUtc.AddMinutes(1)), []);
    }
}
