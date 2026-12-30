using System.Globalization;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData(82200, "later")]
    [InlineData(-82200, "later")]
    [InlineData(-82200, "stream")]
    [InlineData(82200, "switch")]
    [InlineData(82200, "budget")]
    [InlineData(-82200, "expired")]
    public async Task UnpublishedFinalCanUseOnlyTheSpareNativeSlot(int strike, string scenario)
    {
        var clock = new FastClock { Now = At.AddMilliseconds(120) };
        var feed = new SensexContinuationFeed(clock);
        var b = Strike(strike);
        var other = Strike(-strike);
        feed.Track([b, other]);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open, 16)!;
        var start = At.AddMinutes(-1);
        var stamp = start.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        int calls = 0;
        GrowwHistoricalCandle bar = new(stamp, 100, 105, 99, 103, 150, 800);
        Task<GrowwHistoricalCandle?> Fetch(SensexContinuationFeed.Binding key, DateTimeOffset end, CancellationToken token)
        {
            calls++;
            if (calls == 1)
            {
                if (scenario == "switch") { feed.Track([]); feed.Track([b, other]); }
                if (scenario == "stream") feed.Bar(b.Key, start, clock.Now, new(100,105,99,102,120,0));
                if (scenario == "expired") clock.Now = At.AddSeconds(1);
                return Task.FromResult<GrowwHistoricalCandle?>(null);
            }
            return Task.FromResult<GrowwHistoricalCandle?>(bar);
        }
        if (scenario == "budget")
            await feed.RepairAsync(At, -strike, panel, (_,_,_) => Task.FromResult<GrowwHistoricalCandle?>(bar), default);
        await feed.RepairAsync(At, strike, panel, Fetch, default);
        await feed.RepairAsync(At, strike, panel, Fetch, default);
        Assert.Equal(scenario == "later" ? 2 : 1, calls);
        Assert.Equal(scenario == "later" ? 103 : scenario == "stream" ? 102 : 0,
            feed.Snapshot(open, 16)!.Prices[strike][^1].Close);
    }

    [Theory]
    [InlineData(true, "commitFirst")]
    [InlineData(false, "commitFirst")]
    [InlineData(true, "streamFirst")]
    [InlineData(false, "streamFirst")]
    [InlineData(false, "noVolume")]
    [InlineData(false, "wrongContract")]
    [InlineData(true, "wrongMinute")]
    [InlineData(false, "wrongBroker")]
    [InlineData(true, "conflict")]
    [InlineData(false, "stale")]
    public async Task NiftyClosedPairCanJoinOneCommittedLegOnlyWhenMatched(bool savedCash, string scenario)
    {
        var clock = new Clock { Now = At.AddMilliseconds(110) };
        var (feed, future) = NiftyFixture(clock);
        var index = Guid.NewGuid();
        var start = At.AddMinutes(-1);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var wake = feed.WaitAsync(cancel.Token).AsTask();
        feed.ObserveSpot(At, clock.Now, 104);
        void Commit() => feed.NoteCommit(At, savedCash ? null : future.Id);
        if (scenario == "commitFirst") Commit();
        var key = savedCash ? FutureKey : NiftyDecisionFeed.CashKey;
        feed.ObserveBar(key, start, clock.Now, 102, 105, 99, 103, 325);
        clock.Now = At.AddMilliseconds(193);
        feed.ObserveBar(key, start, clock.Now, 102, 105, 99, 103, 325);
        if (scenario != "commitFirst") Commit();
        Assert.True(await wake);
        if (scenario == "stale") clock.Now = At.AddSeconds(1);
        if (scenario == "conflict")
            feed.ObserveBar(NiftyDecisionFeed.CashKey, start, clock.Now, 102, 105, 99, 104, 0);
        List<Candle> Prior(Guid id) => [new(Guid.NewGuid(), id, start.AddMinutes(-1), 60,
            100, 105, 95, 103, 100, "Upstox")];
        var cash = Prior(index);
        var futures = Prior(future.Id);
        var saved = savedCash ? cash : futures;
        var existing = new Candle(Guid.NewGuid(), scenario == "wrongContract" ? Guid.NewGuid() :
            savedCash ? index : future.Id, scenario == "wrongMinute" ? At : start, 60, 100, 105, 95,
            103, scenario == "noVolume" ? 0 : 125, scenario == "wrongBroker" ? "Groww" : "Upstox");
        saved.Add(existing);
        var version = feed.Complete(index, future.Id, cash, futures);
        Assert.Equal(scenario is "commitFirst" or "streamFirst", version.HasValue);
        Assert.Same(existing, saved[^1]);
        Assert.Equal(version.HasValue ? 4 : 3, cash.Count + futures.Count);
        if (version.HasValue)
        {
            Assert.Null(feed.Complete(index, future.Id, cash, futures));
            feed.ResetCash();
            Assert.False(feed.Current(version.Value));
        }
    }

    [Theory]
    [InlineData(0, 125)]
    [InlineData(331, 375)]
    [InlineData(508, 600)]
    [InlineData(1100, 0)]
    public async Task LateNiftyVolumeCorrectionGetsOneStandbyRequest(int correctionMs, int expected)
    {
        var clock = new FastClock();
        var request = new NiftyDecisionFeed.GrowwRequest(Guid.NewGuid(), "NIFTY26DECFUT", FutureKey, 1, At);
        var checks = new List<int>();
        var selected = await GrowwSensexFuturesMarketDataService.FirstStandbyRequestAsync(At, clock, end =>
        {
            var ms = (int)(clock.Now - end).TotalMilliseconds;
            checks.Add(ms);
            return ms >= correctionMs ? request : null;
        }, default);
        Assert.Equal(expected, selected == null ? 0 : checks[^1]);
        Assert.True(checks.Count <= 3);
        Assert.Equal(expected == 0 ? 0 : 1, checks.Count(t => t >= correctionMs));
    }

    [Theory]
    [InlineData(1, "recovered")]
    [InlineData(-1, "recovered")]
    [InlineData(1, "wrongMinute")]
    [InlineData(-1, "stale")]
    [InlineData(1, "disconnect")]
    [InlineData(-1, "roll")]
    [InlineData(1, "streamFirst")]
    [InlineData(-1, "failed")]
    [InlineData(1, "cancel")]
    [InlineData(-1, "zeroVolume")]
    public async Task MissingSensexCloseRacesStreamWithoutOverwritingIt(int side, string scenario)
    {
        var clock = new Clock { Now = At.AddMilliseconds(300) };
        var feed = new SensexContinuationFeed(clock);
        var open = At.AddMinutes(-16);
        var start = At.AddMinutes(-1);
        var option = new Instrument(Guid.NewGuid(), "BSE", $"SENSEX80000{side}",
            InstrumentSegment.FuturesAndOptions, side > 0 ? InstrumentType.CallOption : InstrumentType.PutOption, open);
        option.UpdateBrokerMetadata("123", "BSE-" + option.TradingSymbol, new(2026,12,10), 80000, 20, 5);
        var binding = new SensexContinuationFeed.Binding("BSE_FO|123", option, side * 80000);
        feed.Track([binding]);
        feed.Bar(binding.Key, start, At.AddSeconds(-2), new(100, 105, 99, 101, 130, 931));
        var panel = feed.Snapshot(open, 16)!;
        var ready = feed.MissingOptions(start, binding.SignedStrike);
        using var cancel = new CancellationTokenSource();
        var reads = 0;
        var at = scenario == "wrongMinute" ? At : start;
        var stamp = at.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        GrowwHistoricalCandle row = new(stamp, 100, 105, 99, 103, scenario == "zeroVolume" ? 0 : 150, 7000);
        // Drive the event order inside the in-flight read. Do not make a
        // simulated publication at +300 ms race CI thread-pool scheduling.
        // Exercise the real asynchronous timeout separately below.
        Task Fetch() => feed.RepairAsync(At, binding.SignedStrike, panel, Read, cancel.Token);
        async Task<GrowwHistoricalCandle?> Read(SensexContinuationFeed.Binding _, DateTimeOffset end, CancellationToken token)
        {
            if (++reads > 1) return null;
            await Fetch();
            if (scenario == "disconnect") feed.Disconnect();
            if (scenario == "roll") { feed.Track([]); feed.Track([binding]); }
            if (scenario == "stale") clock.Now = At.AddSeconds(1);
            if (scenario == "cancel") cancel.Cancel();
            if (scenario == "streamFirst")
                feed.Bar(binding.Key, start, clock.Now, new(100, 105, 99, 104, 160, 932));
            if (scenario == "failed") throw new HttpRequestException();
            return row;
        }
        await Fetch();
        Assert.Equal(1, reads);
        var close = feed.Snapshot(open, 16)!.Prices[binding.SignedStrike][^1];
        if (scenario is "recovered" or "streamFirst")
        {
            Assert.True(ready!.IsCompletedSuccessfully);
            Assert.Equal(931, close.Oi);
            Assert.Equal(scenario == "streamFirst" ? 104 : 103, close.Close);
        }
        else
        {
            Assert.False(close.Valid);
            feed.Bar(binding.Key, start, clock.Now, new(100, 105, 99, 102, 170, 934));
            Assert.Equal(102, feed.Snapshot(open, 16)!.Prices[binding.SignedStrike][^1].Close);
        }
    }

    [Theory]
    [InlineData(82200)]
    [InlineData(-82200)]
    public async Task StalledSensexReadTimesOutAndDoesNotReplaceAnArrivingStreamBar(int strike)
    {
        var clock = new Clock { Now = At.AddMilliseconds(300) };
        var feed = new SensexContinuationFeed(clock);
        var binding = Strike(strike);
        feed.Track([binding]);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open, 16)!;
        var result = new TaskCompletionSource<GrowwHistoricalCandle?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = At.AddMinutes(-1);
        var stamp = start.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        CancellationToken deadline = default;
        var read = feed.RepairAsync(At, strike, panel, (_, _, token) =>
        {
            deadline = token;
            return result.Task;
        }, CancellationToken.None);
        await read.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(deadline.IsCancellationRequested);
        Assert.False(feed.Snapshot(open, 16)!.Prices[strike][^1].Valid);
        clock.Now = At.AddMilliseconds(850);
        feed.Bar(binding.Key, start, clock.Now, new(100, 105, 99, 104, 160, 932));
        result.SetResult(new(stamp, 100, 105, 99, 103, 150, 7000));
        Assert.Equal(104, feed.Snapshot(open, 16)!.Prices[strike][^1].Close);
    }
}
