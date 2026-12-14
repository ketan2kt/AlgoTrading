using System.Text;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Fact]
    public async Task StockVolumeSubscriptionUsesExistingSocketAndDoesNotChangeSpotQuotes()
    {
        var clock = new Clock();
        var cache = new PeerTurnVolumeCache(clock);
        var socket = new Socket();
        var factory = new Sockets(socket);
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), factory, clock, leaders: cache);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        for (var minute = 10; minute >= 1; minute--)
        {
            var open = At.AddMinutes(-minute);
            var end = open.AddMinutes(1);
            foreach (var key in PeerTurnVolumeCache.Keys)
                socket.Enqueue(LeaderFrame(key, open, minute == 2 ? 150 : 100, end), true, () => clock.Now = end);
        }
        socket.Enqueue(Frame(At, All(At.ToUnixTimeMilliseconds())), true);
        var received = new List<string>();
        try
        {
            await transport.ConsumeAsync("test-only", quote =>
            {
                received.Add(quote.Market);
                if (received.Count == 3) stop.Cancel();
            }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.Equal(1, factory.Calls);
        Assert.Equal(ExpectedMarkets, received.Order().ToArray());
        var message = Assert.Single(socket.Sent, item =>
            Encoding.UTF8.GetString(item.Bytes).Contains("NSE_EQ|", StringComparison.Ordinal));
        using var json = System.Text.Json.JsonDocument.Parse(message.Bytes);
        var data = json.RootElement.GetProperty("data");
        Assert.Equal("full", data.GetProperty("mode").GetString());
        Assert.Equal(PeerTurnVolumeCache.Keys, data.GetProperty("instrumentKeys").EnumerateArray().Select(k => k.GetString()));
        Assert.True(cache.Read("nifty", NiftyPeerTurnEntryPolicy.Id, BreakBars(Direction.Buy), Direction.Buy)?.Rejected);
    }

    private static StrategyPriceBar[] BreakBars(Direction direction) =>
        Enumerable.Range(0, 5).Select(i => new StrategyPriceBar(At.AddMinutes(i - 5), 100,
            i == 3 && direction == Direction.Buy ? 102 : 101,
            i == 3 && direction == Direction.Sell ? 98 : 99, 100)).ToArray();

    [Theory]
    [InlineData("bank-nifty", BankNiftyEntrySelectionPolicy.RepeatedPeerTurn, 2, Direction.Buy)]
    [InlineData("bank-nifty", BankNiftyEntrySelectionPolicy.RepeatedPeerTurn, 2, Direction.Sell)]
    [InlineData("nifty", NiftyPeerTurnEntryPolicy.Id, 3, Direction.Buy)]
    [InlineData("nifty", NiftyPeerTurnEntryPolicy.Id, 3, Direction.Sell)]
    public void OnlyMatchingFailedBreakAndVolumeSpikeCanReject(string market, string route, int cutoff, Direction side)
    {
        var bars = BreakBars(side);
        var clock = new Clock();
        var cache = new PeerTurnVolumeCache(clock);
        for (var minute = 10; minute > 0; minute--)
        {
            var open = At.AddMinutes(-minute);
            clock.Now = open.AddMinutes(1);
            for (var i = 0; i < 10; i++)
            {
                var v = minute == 2 && i < cutoff ? 150 : 100;
                FeedMinute(cache, PeerTurnVolumeCache.Keys[i], open, v, clock.Now);
            }
        }
        var result = cache.Read(market, route, bars, side);
        Assert.True(result?.Rejected);
        Assert.Equal(cutoff, result?.First);
        Assert.Equal(0, result?.Last);
        Assert.Null(cache.Read("sensex", route, bars, side));
        Assert.Null(cache.Read(market, "ordinary-continuation", bars, side));
        Assert.False(cache.Read(market, route, bars, side == Direction.Buy ? Direction.Sell : Direction.Buy)?.Rejected);
        var held = bars.ToArray();
        held[^1] = held[^1] with { High = 103, Low = 97, Close = side == Direction.Buy ? 102 : 98 };
        Assert.False(cache.Read(market, route, held, side)?.Rejected);
        var count = market == "nifty" ? 10 : 5;
        Assert.False(PeerTurnAbsorptionPolicy.Rejected(bars, side, At, count, cutoff-1, cutoff));
        bars[^1] = bars[^2] with { OpenTimeUtc = bars[^1].OpenTimeUtc };
        Assert.True(PeerTurnAbsorptionPolicy.Rejected(bars, side, At, count, 0, cutoff));
        clock.Now = At.AddMinutes(1);
        Assert.Null(cache.Read(market, route, bars, side));
    }

    [Fact]
    public void IncompleteOrConflictingLeaderBarsCannotVetoAndRecoverAfterFullWindow()
    {
        var clock = new Clock();
        var cache = new PeerTurnVolumeCache(clock);
        var bars = BreakBars(Direction.Buy);
        var key = PeerTurnVolumeCache.Keys[^1];
        for (var minute = 10; minute >= 1; minute--)
        {
            clock.Now = At.AddMinutes(1 - minute);
            foreach (var stock in PeerTurnVolumeCache.Keys)
            {
                if (stock == key && minute == 1) continue;
                FeedMinute(cache, stock, At.AddMinutes(-minute), minute == 2 ? 150 : 100, clock.Now);
            }
        }
        PeerTurnVolumeCache.Reading? Nifty() => cache.Read("nifty", NiftyPeerTurnEntryPolicy.Id, bars, Direction.Buy);
        Assert.True(cache.Read("bank-nifty", BankNiftyEntrySelectionPolicy.RepeatedPeerTurn, bars, Direction.Buy)?.Rejected);
        FeedMinute(cache, key, At, 100, At);
        FeedMinute(cache, key, At.AddMinutes(-1), 100, At.AddSeconds(-5));
        FeedMinute(cache, key, At.AddMinutes(-1), 100, At, "1d");
        Assert.Null(Nifty());
        FeedMinute(cache, key, At.AddMinutes(-1), 100, At);
        FeedMinute(cache, key, At.AddMinutes(-1), 100, At);
        Assert.True(Nifty()?.Rejected);
        FeedMinute(cache, key, At.AddMinutes(-1), 500, At);
        Assert.Null(Nifty());
        for (var i = 0; i < 10; i++)
        {
            clock.Now = At.AddMinutes(i + 1);
            foreach (var stock in PeerTurnVolumeCache.Keys)
                FeedMinute(cache, stock, At.AddMinutes(i), i == 8 ? 150 : 100, clock.Now);
            bars = bars.Select(b => b with { OpenTimeUtc = b.OpenTimeUtc.AddMinutes(1) }).ToArray();
            if (i != 9) Assert.Null(Nifty());
        }
        Assert.True(Nifty()?.Rejected);
    }

    private static void FeedMinute(PeerTurnVolumeCache leaders, string key, DateTimeOffset open, int volume,
        DateTimeOffset published, string interval = "I1")
    {
        var data = LeaderFrame(key, open, volume, published, interval);
        UpstoxIndexStreamCodec.ObserveFutures(data, published, new Dictionary<string,FuturesDisplayContract>(),
            null, leaders: leaders);
    }

    [Fact]
    public void EarlyPeerLimitIsDailyAndMarketSpecificNotPerAttempt()
    {
        var key = MultiMarketPaperTradingService.PeerSessionKey("sensex",At);
        Assert.Equal(key,MultiMarketPaperTradingService.PeerSessionKey("sensex",At.AddHours(2)));
        Assert.NotEqual(key,MultiMarketPaperTradingService.PeerSessionKey("sensex",At.AddDays(1)));
        Assert.NotEqual(key,MultiMarketPaperTradingService.PeerSessionKey("bank-nifty",At));
    }

    [Fact]
    public void BankBreadthUsesCompletedOneMinuteClosesAndRejectsGapsOrRevisions()
    {
        var clock = new Clock();
        var leaders = new PeerTurnVolumeCache(clock);
        void Report(int bank, int minute, double close)
        {
            var open = At.AddMinutes(-minute);
            clock.Now = open.AddMinutes(1);
            var data = LeaderFrame(PeerTurnVolumeCache.Keys[bank],open,100,clock.Now,"I1",close);
            UpstoxIndexStreamCodec.ObserveFutures(data,clock.Now,
                new Dictionary<string,FuturesDisplayContract>(),null,leaders:leaders);
        }
        for (var minute = 12; minute >= 1; minute--)
            for (var i = 0; i < 5; i++)
                if (minute != 1 || i != 4) Report(i,minute,minute==1 && i<3 ? 99 : 100);
        Assert.Null(leaders.FallingBanks(At));
        Report(4,1,101);
        Assert.Equal(3,leaders.FallingBanks(At));
        Assert.Null(leaders.FallingBanks(At.AddMinutes(1)));
        Report(0,1,101);
        Report(0,1,99);
        Assert.Null(leaders.FallingBanks(At));
    }

    private static byte[] LeaderFrame(string key, DateTimeOffset open, int volume,
        DateTimeOffset published, string interval = "I1", double? close = null)
    {
        using var bar = new MemoryStream();
        B(bar, 1, Encoding.UTF8.GetBytes(interval));
        if (close.HasValue) { V(bar,41); bar.Write(BitConverter.GetBytes(close.Value)); }
        V(bar, 48); V(bar, (ulong)volume);
        V(bar, 56); V(bar, (ulong)open.ToUnixTimeMilliseconds());
        using var rows = new MemoryStream();
        B(rows, 1, [10, 2, 49, 100]); // Daily OHLC comes first.
        B(rows, 1, bar.ToArray());
        using var stock = new MemoryStream(); B(stock, 4, rows.ToArray());
        using var full = new MemoryStream(); B(full, 1, stock.ToArray());
        using var feed = new MemoryStream(); B(feed, 2, full.ToArray());
        using var pair = new MemoryStream(); B(pair, 1, Encoding.UTF8.GetBytes(key)); B(pair, 2, feed.ToArray());
        using var packet = new MemoryStream(); V(packet, 8); V(packet, 1); B(packet, 2, pair.ToArray());
        V(packet, 24); V(packet, (ulong)published.ToUnixTimeMilliseconds());
        return packet.ToArray();
    }
}
