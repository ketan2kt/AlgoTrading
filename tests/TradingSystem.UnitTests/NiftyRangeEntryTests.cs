using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class NiftyRangeEntryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpeningBreakWarningSurvivesOnlyForTheSameOiMove(bool put)
    {
        var start = IndexEntrySession.Start(new DateOnly(2026,12,24));
        var bars = Enumerable.Range(0, 20).Select(i =>
        {
            decimal c = 25000m + i * 5m;
            return new StrategyPriceBar(start.AddMinutes(i), c-4, c+2, c-6, c);
        }).ToArray();
        bars[^1] = new(start.AddMinutes(19), 25090, 25092, 25086, 25089);
        if (put) bars = bars.Select(b => b with {Open=50000-b.Open,Close=50000-b.Close,
            High=50000-b.Low,Low=50000-b.High}).ToArray();
        var side = put ? Direction.Sell : Direction.Buy;
        var price = bars[^1].Close;
        var ctx = new StrategyEvaluationContext(Guid.NewGuid(),start.AddMinutes(20),price,
            25030,24970,2,put ? MarketRegime.StrongBearishTrend : MarketRegime.StrongBullishTrend,
            side,.9m,true,true,null,0)
        {
            Vwap=25000,SlowEma=25000,FastEma=price,AtrPercent=800m/price,
            RecentCandles=bars,RelaxedNiftyEntries=true,
            MarketStructure=MarketStructureAnalyzer.Analyze(bars)
        };
        var portfolio = new CompositeTradingStrategy([new OpeningRangeBreakoutStrategy(new())]);
        var chart = portfolio.EvaluateDetailed(ctx);
        Assert.Null(chart.Signal);
        var oi = new StrategySignal(Guid.NewGuid(),NiftyForecastPolicy.Interest,"test",ctx.InstrumentId,
            side,SignalEntryType.Market,price,price+(put?8:-8),price+(put?-16:16),2,.9m,ctx.Regime,
            [],[],ctx.ObservedAtUtc,ctx.ObservedAtUtc.AddMinutes(1));
        decimal Distance(StrategySignal s) => NiftyEntryOpportunityPolicy.InterestBarrierDistance(ctx,chart,s);
        Assert.Equal(119m,Distance(oi));
        Assert.Equal(8m,Distance(oi with { StrategyId=NiftyForecastPolicy.Forecast }));
        Assert.Equal(8m,Distance(oi with { Direction=put?Direction.Buy:Direction.Sell }));
        Assert.Equal(8m,NiftyEntryOpportunityPolicy.InterestBarrierDistance(ctx,new(null,[]),oi));
        Assert.Equal(8m,NiftyEntryOpportunityPolicy.InterestBarrierDistance(ctx,chart with {Signal=oi},oi));
        OptionOpenInterestStrike[] chain = [new(put ? 24850 : 25150, 10000, 10000)];
        Assert.True(OptionOpenInterestEntryPolicy.Evaluate(side,price,8,chain,relaxedNiftyEntries:true).Permitted);
        Assert.False(OptionOpenInterestEntryPolicy.Evaluate(side,price,Distance(oi),chain,relaxedNiftyEntries:true).Permitted);

        // A fresh push still touching the old level uses the nearer test.
        // Clearing the prior high/low without touching that level is independent.
        decimal OnPush(bool touched)
        {
            var next = bars.ToArray();
            if (!touched)
                next[^2] = next[^2] with { Open=put ? 24910 : 25090, High=put ? 24910 : 25092,
                    Low=put ? 24908 : 25090 };
            var close = put ? 24905m : 25095m;
            next[^1] = next[^1] with { Close=close, High=put ? 24914 : 25097, Low=put ? 24903 : 25086 };
            var pushed = ctx with { CurrentPrice=close,RecentCandles=next,AtrPercent=800m/close };
            var evaluation = portfolio.EvaluateDetailed(pushed);
            Assert.Null(evaluation.Signal);
            return NiftyEntryOpportunityPolicy.InterestBarrierDistance(pushed,evaluation,
                oi with { ProposedEntry=close, ProposedStopLoss=close+(put?8:-8) });
        }
        Assert.Equal(13m,OnPush(true),precision: 8);
        Assert.Equal(8m,OnPush(false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcceptedFirstBreakCanReachQuoteSelectionWithOriginalBoundaries(bool put)
    {
        var start = IndexEntrySession.Start(new DateOnly(2026,12,24));
        var bars = Enumerable.Range(0, 30).Select(i =>
        {
            var c = 25200m + i * .7m;
            return new StrategyPriceBar(start.AddMinutes(i), c - .45m, c + 4m, c - 6m, c);
        }).ToArray();
        bars[23] = bars[23] with { High = 25225m };
        bars[27] = bars[27] with { High = 25225m };
        bars[29] = new(start.AddMinutes(29),25220m,25228m,25219m,25227m);
        if (put) bars = bars.Select(b => b with { Open = 50400m-b.Open, High = 50400m-b.Low,
            Low = 50400m-b.High, Close = 50400m-b.Close }).ToArray();
        var side = put ? Direction.Sell : Direction.Buy;
        var features = NiftySignalFeaturePolicy.Calculate(bars, bars.Select(b => b with { Volume = 1000m }).ToArray(),
            new TimeOnly(9,30))!;
        var context = new StrategyEvaluationContext(Guid.NewGuid(),start.AddMinutes(30),bars[^1].Close,
            features.OpeningRangeHigh, features.OpeningRangeLow, features.RelativeFuturesVolume,
            put ? MarketRegime.StrongBearishTrend : MarketRegime.StrongBullishTrend, side, .85m,true,true,null,0)
        {
            Vwap = features.Vwap, SlowEma = features.SlowEma, FastEma = features.FastEma,
            AtrPercent = features.AtrPercent, RecentCandles = bars, RelaxedNiftyEntries = true,
            MarketStructure = MarketStructureAnalyzer.Analyze(bars)
        };
        var portfolio = IndexStrategyPortfolio.Create(new(), new());
        var discovered = portfolio.EvaluateDetailed(context);
        var primary = Assert.IsType<StrategySignal>(discovered.Signal);
        var alternatives = portfolio.ConfirmedAlternatives(context, primary);
        var missing = NiftyEntryOpportunityPolicy.Evaluate(context, discovered, bars, [], confirmedAlternatives: alternatives);
        Assert.Null(missing.Signal);
        Assert.Contains(missing.FailedConditions, reason => reason.Contains("MarketLocationRejected"));
        var previous = Enumerable.Range(0, 375).Select(i => new StrategyPriceBar(
            start.AddDays(-1).AddMinutes(i),25200m,25290m,25110m,25200m)).ToArray();
        var selected = NiftyEntryOpportunityPolicy.Evaluate(context, discovered, bars, previous, confirmedAlternatives: alternatives);
        var routes = IndexChartStrategies.Discover(portfolio, context, bars, new());
        var quiet = context with { RegimeTradingPermitted = false, RegimeBias = null,
            Regime = MarketRegime.LowVolatilityCompression };
        var quietRoutes = IndexChartStrategies.Discover(portfolio, quiet, bars, new());
        Assert.Contains(quietRoutes, s => s.Direction == side &&
            NiftyEntryOpportunityPolicy.QualifyIndependent(IndexChartStrategies.ChartContext(quiet),
                s, bars, previous, quiet.ObservedAtUtc)?.Opportunity != null);
        var acceptedRoutes = routes.Select(signal => NiftyEntryOpportunityPolicy.QualifyIndependent(
            context, signal, bars, previous, context.ObservedAtUtc)).OfType<StrategySignal>().ToArray();
        Assert.Contains(acceptedRoutes, signal => signal.Direction == side && signal.Opportunity != null);
        var trigger = routes.First(s => acceptedRoutes.Any(a => a.SignalId == s.SignalId && a.Direction == side));
        var id = $"{trigger.StrategyId} {(put ? "PE" : "CE")}: ";
        StrategyEvaluationResult Check(StrategyEvaluationContext snapshot, DateTimeOffset now) =>
            NiftyEntryOpportunityPolicy.EvaluateIndependent(snapshot, trigger, bars, previous, now);
        var passed = Check(context, context.ObservedAtUtc);
        Assert.Empty(passed.FailedConditions);
        Assert.Equal(acceptedRoutes.First(s => s.SignalId == trigger.SignalId).Opportunity, passed.Signal!.Opportunity);
        var denied = NiftyEntryOpportunityPolicy.EvaluateIndependent(context, trigger, bars, [], context.ObservedAtUtc);
        Assert.Null(denied.Signal);
        Assert.StartsWith(id, Assert.Single(denied.FailedConditions));
        Assert.Contains("MarketLocationRejected", denied.FailedConditions[0]);
        Assert.StartsWith(id + "SignalExpired", Assert.Single(Check(context, trigger.ExpiresAtUtc).FailedConditions));
        Assert.Equal(id + "DataTradingNotPermitted", Assert.Single(
            Check(context with { DataTradingPermitted = false }, context.ObservedAtUtc).FailedConditions));
        Assert.StartsWith(id + "RegimeTradingNotPermitted", Assert.Single(Check(quiet, quiet.ObservedAtUtc).FailedConditions));
        Assert.All(routes, signal => Assert.Null(NiftyEntryOpportunityPolicy.QualifyIndependent(
            context, signal, bars, previous, signal.ExpiresAtUtc)));
        Assert.True(selected.Signal != null, string.Join("; ", selected.FailedConditions));
        var opportunity = Assert.IsType<EntryOpportunity>(selected.Signal.Opportunity);
        Assert.Equal(side, opportunity.Direction);
        Assert.Equal(put ? 25175m : 25225m, opportunity.AcceptanceLevel);
        Assert.True(EntryOpportunityPolicy.AllowsExecution(opportunity,context.ObservedAtUtc,context.CurrentPrice,bars));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(opportunity,context.ObservedAtUtc,put ? 25165m : 25235m,bars));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanActOnFirstAcceptanceOrASeparateRejectionWithoutWaitingForAnotherPush(bool put)
    {
        var start = IndexEntrySession.Start(new DateOnly(2026,12,24));
        var bars = Enumerable.Range(0, 20).Select(i => new StrategyPriceBar(start.AddMinutes(i),
            99m, i is 15 or 18 ? 100m : 99.4m, 98.6m, 99.2m)).ToList();
        var range = new RangeBreakoutRetestStrategy(new());
        var side = put ? Direction.Sell : Direction.Buy;
        StrategyEvaluationContext Snapshot()
        {
            var data = bars.Select(b => put ? b with { Open = 200-b.Open, Close = 200-b.Close,
                High = 200-b.Low, Low = 200-b.High } : b).ToArray();
            return new(Guid.NewGuid(),data[^1].OpenTimeUtc.AddMinutes(1),data[^1].Close,102m,98m,2m,
                put ? MarketRegime.StrongBearishTrend : MarketRegime.StrongBullishTrend,side,.8m,true,true,null,0)
            {
                Vwap = 100m, SlowEma = 100m, FastEma = data[^1].Close,
                AtrPercent = 1m, RecentCandles = data, RelaxedNiftyEntries = true,
                MarketStructure = new(put ? MarketStructureDirection.Bearish : MarketStructureDirection.Bullish,
                    .85m, 101m, 99m, 3)
            };
        }
        bars.Add(new(start.AddMinutes(20),99.8m,100.6m,99.75m,100.2m));
        var first = Snapshot();
        Assert.Null(range.Evaluate(first with { RelaxedNiftyEntries = false }));
        var early = Assert.IsType<StrategySignal>(new CompositeTradingStrategy([range]).Evaluate(first));
        Assert.Equal(side, early.Direction);
        Assert.Equal(100m, early.IndexConfirmationLevel);
        Assert.True(FirstEntryTimingPolicy.Evaluate(first.RecentCandles,side).Permitted);
        Assert.True(NiftyBreakoutRetestStrategy.AllowsCurrentPrice(early,first.CurrentPrice));
        Assert.False(NiftyBreakoutRetestStrategy.AllowsCurrentPrice(early,100m));
        Assert.False(NiftyBreakoutRetestStrategy.AllowsCurrentPrice(early,put ? 99m : 101m));
        Assert.Null(range.Evaluate(first with { DataTradingPermitted = false }));
        Assert.Null(range.Evaluate(first with { ObservedAtUtc = first.ObservedAtUtc.AddSeconds(-1) }));
        Assert.Null(range.Evaluate(first with { LastSignalAtUtc = first.ObservedAtUtc }));

        bars.Add(new(start.AddMinutes(21),100.15m,100.4m,99.95m,100.35m));
        var retest = Snapshot();
        Assert.Null(range.Evaluate(retest with { RelaxedNiftyEntries = false }));
        var rejection = Assert.IsType<StrategySignal>(range.Evaluate(retest));
        Assert.Equal(100m, rejection.IndexConfirmationLevel);
        Assert.Equal(early.RetestChaseBoundary, rejection.RetestChaseBoundary);
        bars[^1] = bars[^1] with { Low = 99m };
        Assert.Null(range.Evaluate(Snapshot()));
        bars[^1] = bars[^1] with { Low = 99.95m, Open = 100.2m, Close = 100.1m, High = 100.25m };
        Assert.Null(range.Evaluate(Snapshot()));
        bars.Add(new(start.AddMinutes(22),100.1m,100.4m,100.05m,100.35m));
        Assert.Equal(100m, Assert.IsType<StrategySignal>(range.Evaluate(Snapshot())).IndexConfirmationLevel);
        bars.RemoveAt(19);
        Assert.Null(range.Evaluate(Snapshot()));
    }

    [Theory]
    [InlineData(32, false)]
    [InlineData(101, false)]
    [InlineData(32, true)]
    [InlineData(101, true)]
    public void AnAlreadyBrokenOpeningRangeAndANewLowAreNotTwoConfirmations(int minute, bool mirror)
    {
        // 24 Dec 2026 Upstox Nifty spot, 20 completed one-minute bars through
        // 09:47 / 10:56 IST. Only the price sequence is historical; invert for CE.
        (decimal Open, decimal High, decimal Low, decimal Close)[] prices = minute == 32
            ? [
                (25440.95m, 25457.90m, 25435.55m, 25452.65m),
                (25452.55m, 25467.25m, 25447.05m, 25464.40m),
                (25464.45m, 25472.45m, 25461.35m, 25472.35m),
                (25472.60m, 25474.45m, 25446.05m, 25458.85m),
                (25458.60m, 25460.90m, 25443.45m, 25446.30m),
                (25445.30m, 25445.90m, 25424.20m, 25432.30m),
                (25431.80m, 25444.05m, 25430.35m, 25442.95m),
                (25442.70m, 25455.40m, 25440.40m, 25453.80m),
                (25454.00m, 25464.00m, 25447.50m, 25457.65m),
                (25457.85m, 25461.30m, 25450.70m, 25459.45m),
                (25459.05m, 25460.10m, 25435.45m, 25438.60m),
                (25439.15m, 25443.80m, 25436.65m, 25438.40m),
                (25438.00m, 25439.80m, 25425.10m, 25427.35m),
                (25427.70m, 25444.10m, 25425.60m, 25441.65m),
                (25440.90m, 25443.50m, 25420.65m, 25421.45m),
                (25421.50m, 25423.25m, 25418.70m, 25421.45m),
                (25421.95m, 25423.60m, 25412.65m, 25413.80m),
                (25414.05m, 25415.40m, 25399.95m, 25400.75m),
                (25400.65m, 25402.20m, 25392.60m, 25397.45m),
                (25397.70m, 25397.70m, 25382.75m, 25385.45m),
            ]
            : [
                (25322.70m, 25326.35m, 25318.85m, 25324.85m),
                (25324.80m, 25333.35m, 25323.40m, 25331.15m),
                (25331.15m, 25337.80m, 25330.50m, 25334.10m),
                (25334.10m, 25335.50m, 25327.70m, 25333.90m),
                (25333.75m, 25335.10m, 25324.30m, 25327.15m),
                (25327.30m, 25336.55m, 25326.95m, 25333.90m),
                (25333.90m, 25338.30m, 25330.60m, 25336.40m),
                (25336.20m, 25338.05m, 25324.85m, 25327.90m),
                (25328.30m, 25330.45m, 25321.10m, 25328.65m),
                (25328.50m, 25332.50m, 25326.00m, 25330.20m),
                (25330.70m, 25334.80m, 25325.45m, 25334.35m),
                (25334.40m, 25336.80m, 25331.15m, 25334.40m),
                (25334.45m, 25336.85m, 25323.80m, 25326.05m),
                (25325.40m, 25327.10m, 25322.60m, 25324.65m),
                (25324.70m, 25327.05m, 25319.65m, 25320.55m),
                (25320.50m, 25320.65m, 25310.10m, 25313.80m),
                (25313.80m, 25314.70m, 25306.45m, 25307.25m),
                (25307.30m, 25308.40m, 25300.40m, 25301.15m),
                (25301.15m, 25302.95m, 25296.20m, 25300.10m),
                (25300.45m, 25302.35m, 25292.70m, 25294.45m),
            ];
        var end = IndexEntrySession.Start(new DateOnly(2026,12,24)).AddMinutes(minute + 1);
        var bars = prices.Select((p,i) => new StrategyPriceBar(end.AddMinutes(i - prices.Length),
            p.Open,p.High,p.Low,p.Close)).ToArray();
        const decimal pivot = 25418.25m;
        if (mirror) bars = bars.Select(b => b with { Open = 2*pivot-b.Open, Close = 2*pivot-b.Close,
            High = 2*pivot-b.Low, Low = 2*pivot-b.High }).ToArray();
        var price = bars[^1].Close;
        var side = mirror ? Direction.Buy : Direction.Sell;
        var context = new StrategyEvaluationContext(Guid.NewGuid(),end,price,
            mirror ? pivot : pivot+100, mirror ? pivot-100 : pivot, 2m,
            mirror ? MarketRegime.StrongBullishTrend : MarketRegime.StrongBearishTrend,side,.8m,true,true,null,0)
        {
            Vwap = pivot, SlowEma = pivot, FastEma = price,
            AtrPercent = (minute == 32 ? 14.225m : 8.5643m)*100m/price,
            RecentCandles = bars, MarketStructure = MarketStructureAnalyzer.Analyze(bars)
        };
        var range = new RangeBreakoutRetestStrategy(new());
        var opening = new OpeningRangeBreakoutStrategy(new());
        var portfolio = new CompositeTradingStrategy([range, opening]);
        // Legacy pattern checks accept the same extension twice.
        Assert.NotNull(range.Evaluate(context));
        Assert.NotNull(opening.Evaluate(context));
        var nifty = context with { RelaxedNiftyEntries = true };
        Assert.Null(range.Evaluate(nifty));
        Assert.Null(opening.Evaluate(nifty));
        Assert.Null(portfolio.Evaluate(nifty));
        if (minute != 101) return;

        // The 10:51 close first clears 25,321.10, tested at 10:45 and 10:50.
        // The recorded chop gate must still have the last word. A fresh range
        // check must not treat the following tiny bounces as new setups.
        var before = bars[..^5];
        var firstBreak = nifty with { ObservedAtUtc = end.AddMinutes(-5), RecentCandles = before,
            CurrentPrice = before[^1].Close, AtrPercent = 8.725m * 100m / before[^1].Close };
        var initial = range.EvaluateDetailed(firstBreak);
        Assert.True(initial.Signal != null, string.Join("; ", initial.FailedConditions));
        Assert.Equal(mirror ? 2*pivot - 25321.1m : 25321.1m, initial.Signal.IndexConfirmationLevel);
        var tail = bars.ToList();
        foreach (var b in new[] { new StrategyPriceBar(end,25294.55m,25295.9m,25289.65m,25292.15m),
            new StrategyPriceBar(end.AddMinutes(1),25292.2m,25294.25m,25288.45m,25288.55m) })
        {
            tail.Add(mirror ? b with { Open = 2*pivot-b.Open, Close = 2*pivot-b.Close,
                High = 2*pivot-b.Low, Low = 2*pivot-b.High } : b);
            var following = nifty with { RecentCandles = tail, CurrentPrice = tail[^1].Close,
                ObservedAtUtc = b.OpenTimeUtc.AddMinutes(1) };
            Assert.Null(range.Evaluate(following));
        }

    }
}
