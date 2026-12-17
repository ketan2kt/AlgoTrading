using System.Buffers.Binary;
using System.Text;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    private sealed class ThreeFutures : IFuturesDisplaySubscriptions
    {
        public IReadOnlyDictionary<string,FuturesDisplayContract> Subscriptions() =>
            new Dictionary<string,FuturesDisplayContract>
            {
                ["NSE_FO|123"] = new("nifty","NIFTY26DECFUT"),
                ["BSE_FO|789"] = new("sensex","SENSEX26DECFUT")
            };
    }

    [Fact]
    public async Task SilentFutureResubscribesWithoutRestartingOtherPrices()
    {
        var clock = new Clock();
        var pressure = new WorkspaceFuturesPressureCache(clock);
        var socket = new Socket();
        var factory = new Sockets(socket);
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), factory, clock,
            futures: new ThreeFutures(), pressure: pressure);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var later = At.AddSeconds(31);
        socket.Enqueue(FullFrame(later,"NSE_FO|123",101,500,65), true, () => clock.Now=later);
        socket.Enqueue(Frame(later,All(later.ToUnixTimeMilliseconds())), true);
        var received = new List<string>();
        var consuming = transport.ConsumeAsync("test-only", q => received.Add(q.Market), stop.Token);
        await Task.Delay(1600, stop.Token);
        await stop.CancelAsync();
        try { await consuming; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.Equal(1, factory.Calls);
        Assert.Equal(ExpectedMarkets, received.Order().ToArray());
        var messages = socket.Sent.Select(s=>System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(s.Bytes))
            .Where(x=>x.GetProperty("data").GetProperty("mode").GetString()=="full").ToArray();
        Assert.Equal(3, messages.Length);
        Assert.Equal(2, messages[0].GetProperty("data").GetProperty("instrumentKeys").GetArrayLength());
        Assert.Equal("unsub",messages[1].GetProperty("method").GetString());
        Assert.Equal("sub",messages[2].GetProperty("method").GetString());
        Assert.All(messages.Skip(1), m => Assert.Equal("BSE_FO|789",
            Assert.Single(m.GetProperty("data").GetProperty("instrumentKeys").EnumerateArray()).GetString()));
    }

    [Theory]
    [InlineData("nifty", "NSE", "NIFTY26DECFUT", 65)]
    [InlineData("sensex", "BSE", "SENSEX26DECFUT", 20)]
    public void DisplayUsesPriorBookAndIndependentStandbyAndExpires(string market, string exchange, string symbol, int lot)
    {
        var clock = new Clock();
        var data = new WorkspaceFuturesPressureCache(clock);
        var cache = new WorkspaceIndexQuoteCache(clock, data);
        var key = exchange + "_FO|123";
        var contracts = new Dictionary<string, FuturesDisplayContract> { [key] = new(market, symbol) };
        var future = new Instrument(Guid.NewGuid(), exchange, symbol, InstrumentSegment.FuturesAndOptions, InstrumentType.Future, At);
        future.UpdateBrokerMetadata("123", "test", new DateOnly(2026,12,29), null, lot, 5m);
        Assert.Equal(market, WorkspaceFuturesStream.Market(future, new(2026,12,7)));
        Assert.Null(WorkspaceFuturesStream.Market(future, new(2026,12,30)));
        for (var i=0; i<=10; i++)
        {
            var now = clock.Now = At.AddSeconds(i);
            cache.Observe(market, 100, "Groww", now, now);
            var frame = FullFrame(now, key, i%2 == 0 ? 99 : 101, (100+i)*lot, lot);
            UpstoxIndexStreamCodec.ObserveFutures(frame, now, contracts, data);
            UpstoxIndexStreamCodec.ObserveFutures(frame, now, contracts, data);
            data.Observe(market, symbol, "Groww", now, now, 99, 100+i, null, now, 99, 101);
        }
        var quote = cache.Read(market)!;
        Assert.Equal("Groww", quote.Provider);
        Assert.Equal(3, quote.FuturesPressure!.Count);
        Assert.All(quote.FuturesPressure, row =>
        {
            Assert.Equal("Upstox", row.Provider);
            Assert.Equal(50, row.BuyPercent);
            Assert.Equal(100, row.CoveragePercent);
            Assert.Equal("Medium", row.Confidence);
            Assert.Equal(10, row.Samples);
        });
        var stamp = clock.Now = At.AddSeconds(19);
        data.Observe(market, symbol, "Groww", stamp, null, null, null, null, stamp, 99, 101);
        stamp = clock.Now = stamp.AddMilliseconds(500);
        data.Observe(market, symbol, "Groww", stamp, stamp, 99, 111, null, null, null, null);
        var standby = cache.Read(market)!.FuturesPressure![0];
        Assert.Equal("Groww", standby.Provider);
        Assert.Equal(0, standby.BuyPercent);
        Assert.Equal("Low", standby.Confidence);
        Assert.Equal(At.AddSeconds(10), cache.Read(market)!.SourceAtUtc);
        data.Reset("Upstox");
        for (var j = 0; j <= 3; j++)
        {
            var t = clock.Now = At.AddSeconds(20+j);
            UpstoxIndexStreamCodec.ObserveFutures(FullFrame(t, key, 101, (999+j)*lot, lot), t, contracts, data);
        }
        Assert.Equal(100, cache.Read(market)!.FuturesPressure![0].BuyPercent);
        Assert.Equal(3, cache.Read(market)!.FuturesPressure![0].Samples);
        clock.Now = clock.Now.AddSeconds(9);
        Assert.Null(cache.Read(market)!.FuturesPressure);
    }

    [Fact]
    public void MinuteBoundaryResetsOnlyTheNewBucketAndUnseenTradesCannotKeepTheSplitFresh()
    {
        var clock = new Clock();
        var data = new WorkspaceFuturesPressureCache(clock);
        for (var i=0; i<=5; i++)
        {
            var at = clock.Now = At.AddSeconds(55+i);
            data.Observe("nifty","NIFTY26DECFUT","Upstox",at,at,101,100+i,1,at,99,101);
        }
        var rows = data.Read("nifty")!;
        Assert.Null(rows[0].BuyPercent);
        Assert.Equal(1,rows[0].Samples);
        Assert.Equal(5,rows[1].Samples);
        Assert.Equal(5,rows[2].Samples);
        var now = clock.Now = At.AddSeconds(69);
        data.Observe("nifty","NIFTY26DECFUT","Upstox",now,now,100,105,1,now,99,101);
        Assert.Null(data.Read("nifty"));
    }

    [Fact]
    public void UnknownVolumeAndWithdrawnBooksNeverManufactureDirection()
    {
        var clock = new Clock();
        var data = new WorkspaceFuturesPressureCache(clock);
        void Tick(int second, int volume, int price, int bid = 99, int ask = 101)
        {
            var t = clock.Now = At.AddSeconds(second);
            data.Observe("nifty","NIFTY26DECFUT","Upstox",t,t,price,volume,1,t,bid,ask);
        }
        Tick(0, 10, 99);
        Tick(1, 20, 101);
        Tick(2, 21, 100, 101, 99);
        Tick(3, 22, 99);
        Assert.Null(data.Read("nifty")![0].BuyPercent);
        Tick(4, 23, 99);
        Tick(5, 24, 101);
        var row = data.Read("nifty")![0];
        Assert.Equal(67, row.BuyPercent);
        Assert.Equal(21, row.CoveragePercent);
        Assert.Equal("Low", row.Confidence);
        Assert.Null(data.Read("sensex"));
        Tick(6, 2, 99);
        Assert.Null(data.Read("nifty"));
    }

    private static byte[] FullFrame(DateTimeOffset now, string key, double last, int volume, int qty,
        DateTimeOffset? tradeAt = null, int bidSize = 10, int? nextSize = null, bool crossed = false)
    {
        static void D(Stream stream, int field, double number)
        {
            V(stream, (ulong)(field*8+1));
            var bytes = new byte[8];
            BinaryPrimitives.WriteDoubleLittleEndian(bytes,number);
            stream.Write(bytes);
        }
        using var quote = new MemoryStream();
        V(quote,8); V(quote,(ulong)bidSize); D(quote,2,99);
        V(quote,24); V(quote,10); D(quote,4,101);
        using var levels = new MemoryStream(); B(levels,1,quote.ToArray());
        if (nextSize is { } size)
        {
            using var second = new MemoryStream();
            V(second,8); V(second,(ulong)size); D(second,2,crossed ? 102 : 98);
            V(second,24); V(second,10); D(second,4,102);
            B(levels,1,second.ToArray());
        }
        using var ltpc = new MemoryStream();
        D(ltpc,1,last); V(ltpc,16); V(ltpc,(ulong)(tradeAt ?? now).ToUnixTimeMilliseconds()); V(ltpc,24); V(ltpc,(ulong)qty);
        using var market = new MemoryStream();
        B(market,1,ltpc.ToArray()); B(market,2,levels.ToArray()); V(market,48); V(market,(ulong)volume);
        using var full = new MemoryStream(); B(full,1,market.ToArray());
        using var feed = new MemoryStream(); B(feed,2,full.ToArray());
        using var pair = new MemoryStream(); B(pair,1,Encoding.UTF8.GetBytes(key)); B(pair,2,feed.ToArray());
        using var frame = new MemoryStream(); V(frame,8); V(frame,1); B(frame,2,pair.ToArray());
        V(frame,24); V(frame,(ulong)now.ToUnixTimeMilliseconds());
        return frame.ToArray();
    }
}
