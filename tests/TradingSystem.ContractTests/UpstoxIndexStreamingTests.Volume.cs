using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Infrastructure.MarketData;
using Binding = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.Binding;
using TradeStamp = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.TradeStamp;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Fact]
    public async Task DelayedSpoolDoesNotHoldUpScoringOrLoseRecordOrder()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lane = new TradingSystem.Infrastructure.Diagnostics.SelectionEvidence(true);
        var order = new List<int>();
        await lane.WriteAsync(async () => { start.SetResult(); await release.Task; order.Add(1); })
            .WaitAsync(TimeSpan.FromSeconds(2));
        await start.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await lane.WriteAsync(() => { order.Add(2); return Task.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(2));
        var drain = lane.DisposeAsync().AsTask();
        Assert.False(drain.IsCompleted);
        release.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([1,2],order);
    }

    [Fact]
    public void QuietProofRequiresAnExactTimestampedBrokerResponse()
    {
        var key = Strike(82300).Key;
        var last = At.AddSeconds(-2).ToUnixTimeMilliseconds();
        var row = new { instrument_token = key, last_trade_time = last.ToString(System.Globalization.CultureInfo.InvariantCulture),
            timestamp = At, last_price = 111, volume = 1500 };
        Dictionary<string,TradeStamp> Parse(object data) => UpstoxPaperDataClient.ParseStamps(
            JsonSerializer.SerializeToElement(new { status = "success", data }),new HashSet<string> { key },At,At);
        Assert.Equal(new TradeStamp(last,111,1500),Parse(new { row })[key]);
        Assert.Empty(Parse(new { row, duplicate = row }));
        Assert.Empty(Parse(new { old = row with { timestamp = At.AddMilliseconds(-1) } }));
        Assert.Empty(Parse(new { future = row with { timestamp = At.AddMilliseconds(1) } }));
        Assert.Empty(Parse(new { wrong = row with { instrument_token = Strike(-82300).Key } }));
    }

    [Theory]
    [InlineData(82200)]
    [InlineData(-82200)]
    public void DelayedRolloverNeedsExactMinuteAndUnchangedPostCloseEvidence(int side)
    {
        var b = Strike(side);
        var ts = At.AddMinutes(-1).ToUnixTimeMilliseconds();
        var stamp = new TradeStamp(ts+59113,349.5m,220480);
        var before = new Dictionary<string, TradeStamp> { [b.Key] = stamp };
        var row = new { instrument_token = b.Key, last_price = 349.5m, prev_ohlc = new { ts = ts-60000 },
            live_ohlc = new { ts, open = 358.05, high = 363.3, low = 349.5, close = 349.5, volume = 900 } };
        Dictionary<string, Premium> Parse(object data, TradeStamp after) => UpstoxPaperDataClient.ParseUnrolled(
            JsonSerializer.SerializeToElement(new { status = "success", data }),before,
            new Dictionary<string, TradeStamp> { [b.Key] = after },At);
        Assert.Equal(349.5m,Parse(new { row },stamp)[b.Key].Close);
        Assert.Empty(Parse(new { row, copy = row },stamp));
        Assert.Empty(Parse(new { row },stamp with { Total = 220500 }));
        Assert.Empty(Parse(new { row },stamp with { Epoch = stamp.Epoch + 1 }));
        Assert.Empty(Parse(new { row },stamp with { Price = 349.55m }));
        Assert.Empty(Parse(new { other = row with { last_price = 350 } },stamp));
        Assert.Empty(Parse(new { other = row with { prev_ohlc = new { ts } } },stamp));
        Assert.Empty(Parse(new { other = row with { live_ohlc = row.live_ohlc with { ts = ts+60000 } } },stamp));
        Assert.Empty(Parse(new { other = row with { live_ohlc = row.live_ohlc with { volume = 0 } } },stamp));
    }

    private sealed class StampSource : ISensexOptionSnapshots, ISensexVolumeCheck
    {
        public required Func<Dictionary<string, TradeStamp>> Read;
        public Task<Dictionary<string, TradeStamp>> ReadStampsAsync(Binding[] keys, DateTimeOffset end,
            CancellationToken token) => Task.FromResult(Read());
        public Task<Dictionary<string, Premium>> ClosesAsync(Binding[] keys, DateTimeOffset end,
            CancellationToken token) => throw new NotSupportedException();
        public Task<GrowwQuote?> TradeAsync(Binding b, CancellationToken token) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("match")]
    [InlineData("disconnect")]
    [InlineData("change")]
    [InlineData("volume")]
    [InlineData("price")]
    [InlineData("time")]
    [InlineData("newer")]
    [InlineData("native")]
    [InlineData("late")]
    public void QuietCloseRequiresSameContractAndTradeOnBothSides(string kind)
    {
        var clock = new Clock { Now = At.AddMilliseconds(300) };
        var keys = new[] { Strike(82300), Strike(-82300) };
        var stamp = new TradeStamp(At.AddSeconds(-3).ToUnixTimeMilliseconds(),103,2000);
        var source = new StampSource { Read = () => [] };
        var feed = new SensexContinuationFeed(clock,source);
        feed.Track(keys);
        foreach (var b in keys)
            feed.Bar(b.Key,At.AddMinutes(-1),At.AddSeconds(-2),new(99,104,95,103,180,500),stamp);
        source.Read = () =>
        {
            if (kind == "disconnect") feed.Disconnect();
            if (kind == "change") { feed.Track([]); feed.Track(keys); }
            if (kind == "late") clock.Now = At.AddSeconds(1);
            foreach (var b in keys)
            {
                if (kind == "native") feed.Bar(b.Key,At.AddMinutes(-1),At,new(101,109,100,107,900,0));
                if (kind == "newer") feed.Print(b.Key,At,At,Book(At,104));
            }
            return keys.ToDictionary(b => b.Key, _ => kind switch
            {
                "time" => stamp with { Epoch = stamp.Epoch + 1 },
                "price" => stamp with { Price = 100 },
                "volume" => stamp with { Total = 2100 },
                _ => stamp
            });
        };
        feed.CheckQuietStrikes(At, default);
        Assert.All(feed.Snapshot(At.AddMinutes(-16),16)!.Prices.Values,
            v => Assert.Equal(kind == "match" ? 103 : kind == "native" ? 107 : 0,v[^1].Close));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task PrimesBothSidesBeforeCashAndStopsWhenComplete(int side)
    {
        var clock = new FastClock { Now = At.AddMilliseconds(50) };
        var reads = new List<int>();
        var source = new OptionSnapshots { ReadBars = (keys, _, _) =>
        {
            reads.Add((int)(clock.Now - At).TotalMilliseconds);
            return Task.FromResult(keys.Where(b => reads.Count == 3 || b.SignedStrike == 82300 * side)
                .ToDictionary(b => b.Key, _ => new Premium(106,110,98,105,160,0)));
        }};
        var feed = new SensexContinuationFeed(clock, source);
        feed.Track([Strike(82300), Strike(-82300)]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var ready = feed.MissingOptions(At.AddMinutes(-1), -82300 * side);
        feed.Prime(At.AddMinutes(1),stop.Token);
        feed.Prime(At,stop.Token);
        feed.Prime(At,stop.Token);
        await ready!.WaitAsync(stop.Token);
        Assert.Equal([50,325,700],reads);
        Assert.Equal(2,feed.BatchReport(At)!.Recovered);
        Assert.All(feed.Snapshot(At.AddMinutes(-16),16)!.Prices.Values,v => Assert.Equal(105,v[^1].Close));
    }

    [Theory]
    [InlineData(1, 980, false)]
    [InlineData(-1, 980, false)]
    [InlineData(1, 1000, true)]
    [InlineData(-1, 1000, true)]
    [InlineData(1, 1020, false)]
    [InlineData(-1, 1020, false)]
    public void OnlyReconciledDayVolumeCanVerifyRollover(int side, long total, bool complete)
    {
        var b = Strike(side * 82300);
        var feed = new SensexContinuationFeed(new Clock { Now = At.AddMilliseconds(500) });
        feed.Track([b]);
        var at = At.AddMilliseconds(-850);
        feed.Bar(b.Key,At.AddMinutes(-1),at,new(100,107,94,102,500,900),new(at.ToUnixTimeMilliseconds(),102,920));
        var now = At.AddMilliseconds(140);
        feed.Bar(b.Key,At,now,new(105,106,99,104,80,990),new(now.ToUnixTimeMilliseconds(),104,total));
        var last = feed.Snapshot(At.AddMinutes(-16),16)!.Prices[b.SignedStrike][^1];
        Assert.Equal(complete,last.Valid);
        if (complete) Assert.Equal(new Premium(100,107,94,102,500,900),last);
    }
}
