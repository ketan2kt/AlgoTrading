using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.ContractTests;

public sealed class NiftyMomentumInputTests
{
    private sealed class ReferenceClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public TaskCompletionSource FailureRecorded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow()
        {
            var read = Now;
            FailureRecorded.TrySetResult();
            return read;
        }
    }

    [Fact]
    public async Task HistoryRetriesFromCompletionOnlyOnceAndDoesNotReuseYesterday()
    {
        var clock = new ReferenceClock();
        var cache = new EntryReferenceCache<int, string>(clock);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        Task<string?> Load() => Interlocked.Increment(ref attempts) == 1 ? release.Task : Task.FromResult<string?>("ready");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(cache.Get(1, Load));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Null(cache.Get(1, Load));
        release.SetResult(null);
        await clock.FailureRecorded.Task.WaitAsync(cancel.Token);
        clock.Now = clock.Now.AddSeconds(9);
        Assert.Null(cache.Get(1, Load));
        clock.Now = clock.Now.AddSeconds(1);
        while (cache.Get(1, Load) == null) await Task.Delay(5, cancel.Token);
        Assert.Equal("ready", cache.Get(1, Load));
        Assert.Equal(2, attempts);
        Assert.Null(cache.Get(2, Load));
    }

    [Theory]
    [InlineData("NSE", "NIFTY")]
    [InlineData("BSE", "SENSEX")]
    public async Task IncompleteSuccessRecoversWholeDaysButNeverCombinesHalves(string exchange, string symbol)
    {
        var day = new DateOnly(2026, 12, 14);
        var open = IndexEntrySession.Start(day);
        GrowwHistoricalCandle[] Bars(int d, decimal price) => Enumerable.Range(0, 375)
            .Select(i => new GrowwHistoricalCandle(open.AddDays(d).AddMinutes(i).ToOffset(TimeSpan.FromMinutes(330))
                .ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                100, 110, 90, price, 1, null)).ToArray();
        var req = new GrowwHistoricalCandleRequest(exchange, "CASH", symbol, open, open.AddDays(7).AddMinutes(-1), "1minute");
        var primary = new GrowwHistoricalCandles([.. Bars(0, 101), .. Bars(1, 102)[..374], .. Bars(2, 103)[..200]], null, 1);
        var other = new GrowwHistoricalCandles([.. Bars(0, 104), .. Bars(1, 105), .. Bars(2, 106)[200..], .. Bars(7, 107)],
            null, 1) { Source = "Upstox" };
        var days = await EntryReferenceRecovery.WeekAsync(req, (_, _) => Task.FromResult(primary),
            (_, _) => Task.FromResult(other), default);
        Assert.Equal(2, days.Count);
        Assert.Equal(101, days[day][0].Close);
        Assert.Equal(105, days[day.AddDays(1)][0].Close);
    }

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
