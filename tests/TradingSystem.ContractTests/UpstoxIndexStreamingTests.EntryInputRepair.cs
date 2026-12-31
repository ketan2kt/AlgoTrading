using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using Missing = TradingSystem.Infrastructure.Execution.NiftyPendingInputs.Missing;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData(1,5)]
    [InlineData(-1,5)]
    [InlineData(1,10)]
    [InlineData(-1,10)]
    public void HistoryBackoffReopensWhenClosedLookbackBecomesInsufficient(int side, int lots)
    {
        var time = new Clock { Now = At.AddSeconds(3) };
        var feed = new SensexContinuationFeed(time);
        var open = At.AddMinutes(-20);
        var option = new Instrument(Guid.NewGuid(), "BSE", $"SENSEX80000{side}",
            InstrumentSegment.FuturesAndOptions, side > 0 ? InstrumentType.CallOption : InstrumentType.PutOption, open);
        option.UpdateBrokerMetadata("123", "BSE-" + option.TradingSymbol, new(2026,12,10), 80000, 20, 5);
        var binding = new SensexContinuationFeed.Binding("BSE_FO|123", option, side * 80000);
        feed.Track([binding]);
        GrowwHistoricalCandle Row(int ago) => new(At.AddMinutes(-ago).ToOffset(TimeSpan.FromMinutes(330))
            .ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), 100,105,96,101,20*lots,501);
        void Close(int minute) => feed.Bar(binding.Key, At.AddMinutes(minute - 1), At.AddMinutes(minute),
            new(100,106,95,103,20*lots,100));

        var seed = Assert.Single(feed.MissingHistory(open, At));
        Assert.True(feed.Reserve(seed));
        Close(0);
        var rows = Enumerable.Range(2,9).Where(i => i != 3).Select(Row).ToArray();
        Assert.Equal(8, feed.Restore(seed,open,rows));
        time.Now = At.AddMinutes(1).AddSeconds(3);
        Close(1);
        Assert.Empty(feed.MissingHistory(open, At.AddMinutes(1))); // Still 9 of 10.

        // The newest close exists, but another gap has rolled into the last ten.
        time.Now = At.AddMinutes(3).AddSeconds(3);
        Close(3);
        var end = At.AddMinutes(3);
        var observed = new SensexContinuationFeed.ObservedChain(feed.Snapshot(open,23)!);
        Assert.Empty(observed.HistoryShortfalls());
        Assert.True(observed.TryGetValue(binding.SignedStrike, out _));
        Assert.Equal(8, observed.HistoryShortfalls()[binding.SignedStrike]);
        var repair = Assert.Single(feed.MissingHistory(open, end));
        Assert.True(feed.Reserve(repair));
        Assert.False(feed.Reserve(repair));
        Assert.Empty(feed.MissingHistory(open, end));
        Assert.Equal(1, feed.Restore(repair,open,[Row(-1), Row(-2)]));
        var chain = feed.Snapshot(open,23)!.Prices[binding.SignedStrike];
        Assert.Equal(9, chain[^10..].Count(p => p.Valid));
        Assert.Equal(103, chain[^1].Close);
        time.Now = At.AddMinutes(4).AddSeconds(3);
        Close(4);
        Assert.Empty(feed.MissingHistory(open, At.AddMinutes(4)));
    }

    [Theory]
    [InlineData(1,5)]
    [InlineData(-1,5)]
    [InlineData(1,10)]
    [InlineData(-1,10)]
    public void ColdStripRestoresOnlyPriorVerifiedCandles(int side, int lots)
    {
        var time = new Clock { Now = At.AddSeconds(3) };
        var feed = new SensexContinuationFeed(time);
        var open = At.AddMinutes(-20);
        var option = new Instrument(Guid.NewGuid(), "BSE", $"SENSEX80000{side}",
            InstrumentSegment.FuturesAndOptions, side > 0 ? InstrumentType.CallOption : InstrumentType.PutOption, open);
        option.UpdateBrokerMetadata("123", "BSE-" + option.TradingSymbol, new(2026,12,10), 80000, 20, 5);
        var binding = new SensexContinuationFeed.Binding("BSE_FO|123", option, side * 80000);
        feed.Track([binding]);
        var seed = Assert.Single(feed.MissingHistory(open, At));
        Assert.True(feed.Reserve(seed));
        Assert.False(feed.Reserve(seed));
        GrowwHistoricalCandle Row(int ago) => new(At.AddMinutes(-ago).ToOffset(TimeSpan.FromMinutes(330))
            .ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), 100,105,96,101,20*lots,501);
        var rows = Enumerable.Range(0,23).Select(Row).Append(Row(13)).Append(Row(14) with { Close = 104 }).ToArray();
        feed.Bar(binding.Key, At.AddMinutes(-4), At.AddMinutes(-3), new(100,106,95,103,110,100));
        Assert.Equal(16, feed.Restore(seed,open,rows));
        var chain = feed.Snapshot(open,20)!.Prices[binding.SignedStrike];
        Assert.Equal(103,chain[^4].Close);
        Assert.False(chain[^1].Valid);
        Assert.False(chain[^13].Valid);
        Assert.False(chain[^14].Valid);
        Assert.Equal(9,chain[^10..].Count(x => x.Valid));
        feed.Disconnect();
        Assert.Equal(0,feed.Restore(seed,open,[Row(13)]));
        feed.Track([]);
        feed.Track([binding]);
        Assert.Equal(0,feed.Restore(seed,open,rows));
        var next = Assert.Single(feed.MissingHistory(open, At));
        time.Now = At.AddMinutes(1);
        Assert.Equal(0,feed.Restore(next,open,rows));
    }

    [Theory]
    [InlineData("nifty",5)]
    [InlineData("nifty",10)]
    [InlineData("sensex",5)]
    [InlineData("sensex",10)]
    public async Task SlowStudyCannotHoldEitherLane(string market, int lots)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var queue = new DirectionalObservationWriter(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DirectionalObservationWriter>.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = queue.DrainAsync(async (row,ct) =>
        {
            if (row.At == At)
            {
                began.SetResult();
                await release.Task.WaitAsync(ct);
                throw new TimeoutException();
            }
            if (row.Market == market && row.Bars[0].Volume == lots*20) done.SetResult();
        },stop.Token);
        StrategyPriceBar[] bars = [new(At,100,101,99,100,lots*20)];
        queue.Enqueue(market,Guid.NewGuid(),At,bars,100,101,99);
        await began.Task.WaitAsync(stop.Token);
        queue.Enqueue(market,Guid.NewGuid(),At.AddMinutes(1),bars,100,101,99);
        bars[0] = bars[0] with { Volume = 0 };
        release.SetResult();
        await done.Task.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);
        queue.Dispose();
    }

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public void MissingInputsDoNotBecomeTerminalOrReplayNextMinute(bool peer, bool history)
    {
        var p = new NiftyPendingInputs();
        var inputs = (peer ? Missing.Peer : 0) | (history ? Missing.History : 0);
        Assert.True(p.Defer(At,At,inputs));
        Assert.False(p.Ready(At,At.AddMilliseconds(1),false,false));
        Assert.True(p.Ready(At,At.AddSeconds(12),peer,history));
        Assert.False(p.Ready(At,At.AddSeconds(13),true,true));
        Assert.True(p.Defer(At,At.AddSeconds(13),Missing.Candles));
        Assert.False(p.Ready(At,At.AddSeconds(13),true,true));
        Assert.True(p.Ready(At,At.AddSeconds(14),true,true));
        Assert.False(p.Defer(At,At.AddSeconds(15),Missing.Candles));
        Assert.True(p.Defer(At,At.AddSeconds(16),inputs));
        Assert.False(p.Ready(At,At.AddMinutes(1),true,true));
        Assert.False(p.Ready(At.AddMinutes(1),At.AddMinutes(1),true,true));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public async Task IndependentStockRecoverySurvivesFiveMinuteComparison(int lots)
    {
        var time = new Clock { Now = At.AddMilliseconds(575) };
        var cache = new PeerTurnVolumeCache(time);
        var open = At.AddMinutes(-1);
        var wake = cache.MissingCloses(open)!;
        int reads = 0;
        Task Read(PeerTurnVolumeCache.Request r, CancellationToken token)
        {
            reads++;
            foreach (var k in r.Missing) cache.Supply(r,k,100);
            return Task.CompletedTask;
        }
        await cache.RecoverClosesAsync(At,Read,default);
        await cache.RecoverClosesAsync(At,Read,default);
        Assert.Equal(1,reads);
        Assert.True(wake.IsCompletedSuccessfully);
        time.Now=At.AddMinutes(5);
        var latest = cache.RequestMissing(time.Now,true)!;
        foreach (var k in latest.Missing) cache.Supply(latest,k,102);
        var stocks = cache.Closes(open,6);
        Assert.All(stocks.Values,v=>Assert.Equal(100,v[0]));
        Assert.Equal(10,stocks.Values.Count(s => s[5] > s[0]));
        Assert.True(cache.Observe(PeerTurnVolumeCache.Keys[0],time.Now.AddMinutes(-1),20*lots,time.Now,103));
        Assert.Equal(103,cache.Closes(open,6)["hdfcbank"][5]);
        cache.ResetPrints();
        Assert.All(cache.Closes(open,6).Values,v=>Assert.Equal(0,v[0]));
    }
}
