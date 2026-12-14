using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.ContractTests;

public sealed class NiftyMomentumInputTests
{
    [Fact]
    public void ReadsOnlyCompletedLegAtDecisionFromNamedProvider()
    {
        var end = IndexEntrySession.Start(new DateOnly(2026, 12, 14)).AddMinutes(20);
        var last = new GrowwHistoricalCandle("2026-12-14T09:34:00", 20, 22, 19, 21, 10, 100);
        var prior = last with { SourceTimestamp = "2026-12-14T09:29:00", Close = 20m };
        var live = last with { SourceTimestamp = "2026-12-14T09:35:00", Close = 22m };
        var data = new GrowwHistoricalCandles([live, prior, last], null, 1);
        var read = AutomatedPaperTradingService.Leg(data, "Groww", end);
        Assert.Equal(21m, read?.Close);
        Assert.Equal(20m, read?.Before);
        Assert.Null(AutomatedPaperTradingService.Leg(data, "Upstox", end));
        Assert.Null(AutomatedPaperTradingService.Leg(data with { IntervalInMinutes = 5 }, "Groww", end));
        Assert.Null(AutomatedPaperTradingService.Leg(data with { Candles = [prior, live] }, "Groww", end));
        Assert.Null(AutomatedPaperTradingService.Leg(data with { Candles = [last, last] }, "Groww", end));
        Assert.Null(AutomatedPaperTradingService.Leg(data with { Candles = [last with { Volume = 0 }] }, "Groww", end));
        Assert.Equal(21m, AutomatedPaperTradingService.Leg(data with { Source = "Upstox" }, "Upstox", end)?.Close);
    }

    [Fact]
    public void HistoryExcludesCurrentPartialAndDuplicateDaysAndUsesPreviousTwentyRanges()
    {
        var open = IndexEntrySession.Start(new DateOnly(2026, 12, 14));
        var days = new SortedDictionary<DateOnly, StrategyPriceBar[]>();
        var sample = Enumerable.Range(0, 42).SelectMany(d => Enumerable.Range(0, 375).Select(t =>
            new StrategyPriceBar(open.AddDays(d - 41).AddMinutes(t), 100, 110, 90, t == 19 ? 105 : 101))).ToArray();
        sample[0] = sample[1];
        NiftyMomentumHistory.Merge(days, sample, open);
        Assert.Equal(40, days.Count);
        var values = NiftyMomentumHistory.Build(days.Values.ToArray());
        Assert.Equal(new NiftyMomentumPolicy.Reference(20, 101, .25m), values[3]);
        Assert.Equal(.05m, values[4].MedianOpenMove);
    }
}
