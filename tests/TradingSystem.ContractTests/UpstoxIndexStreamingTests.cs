using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

[Collection(nameof(FeedDeadlineCollection))]
public sealed partial class UpstoxIndexStreamingTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 7, 6, 0, 0, TimeSpan.Zero);
    private static readonly string[] ExpectedMarkets = ["nifty", "sensex"];
    private static readonly double[] ExpectedRetrySeconds = [1, 2, 4, 8, 16, 30, 30];
    private static IConfiguration Config(string role = "Website", string? credential = "test-only") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ApplicationRole"] = role, ["ReplayBackup:Host"] = "Website", ["ReplayBackup:UpstoxAnalyticsToken"] = credential }).Build();

    [Fact]
    public void OptionStreamRequiresExplicitIdentityAndExchangeTradeTime()
    {
        var allowed = new Dictionary<string, string> { ["NSE_FO|123"] = "NSE_FO|123" };
        var rows = UpstoxIndexStreamCodec.Decode(Frame(At, [("NSE_FO|123", 100, At.ToUnixTimeMilliseconds())]),
            At.AddMilliseconds(100), allowed, allowPublicationClock: false);
        Assert.Single(rows);
        Assert.Equal("NSE_FO|123", rows[0].Market);
        Assert.Empty(UpstoxIndexStreamCodec.Decode(Frame(At, [("NSE_FO|123", 100, 0)]), At,
            allowed, allowPublicationClock: false));
        Assert.Empty(UpstoxIndexStreamCodec.Decode(Frame(At, [("NSE_FO|999", 100, At.ToUnixTimeMilliseconds())]), At,
            allowed, allowPublicationClock: false));
    }

    [Fact]
    public async Task ExistingConnectionSubscribesOpenOptionsAcrossBothMarketsWithoutChangingTradingBooks()
    {
        var clock = new Clock(); var socket = new Socket(); var optionCache = new WorkspaceOptionStreamCache();
        var nifty = new GrowwQuoteRequest("NSE", "FNO", "NIFTYCE");
        var sensex = new GrowwQuoteRequest("BSE", "FNO", "SENSEXCE");
        optionCache.SetActive("nifty", [("NSE_FO|1", nifty)]);
        optionCache.SetActive("sensex", [("BSE_FO|3", sensex)]);
        socket.Enqueue(Frame(At, All()), true);
        socket.Enqueue(Frame(At, [("NSE_FO|1", 100, At.ToUnixTimeMilliseconds()),
            ("NSE_FO|2", 200, At.ToUnixTimeMilliseconds()), ("BSE_FO|3", 300, At.ToUnixTimeMilliseconds())]), true);
        using var stop = new CancellationTokenSource();
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), new Sockets(socket), clock, optionCache);
        var running = transport.ConsumeAsync("test-only", _ => { }, stop.Token);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (optionCache.Read(sensex, At, At.AddSeconds(-1)) is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(100m, optionCache.Read(nifty, At, At.AddSeconds(-1))!.Price);
        Assert.Equal(300m, optionCache.Read(sensex, At, At.AddSeconds(-1))!.Price);
        var books = new ProtectionQuoteCache();
        foreach (var (request, expected) in new[] { (nifty, 100m), (sensex, 300m) })
        {
            var valuation = WorkspaceValuationReader.SelectDisplayQuote(request, At.AddSeconds(-1), At, books, optionCache);
            Assert.Equal(expected, valuation.Price); Assert.Equal("Fresh", valuation.Quote.Status);
            Assert.False(books.TryGet(request, At, out _)); // Display ticks never reach stop/entry books.
        }
        Assert.Equal(2, socket.Sent.Count);
        using var subscription = JsonDocument.Parse(socket.Sent[1].Bytes);
        Assert.Equal("ltpc", subscription.RootElement.GetProperty("data").GetProperty("mode").GetString());
        Assert.Equal(2, subscription.RootElement.GetProperty("data").GetProperty("instrumentKeys").GetArrayLength());
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task ClosingAndOpeningContractsUpdatesSubscriptionsAndReconnectResubscribes()
    {
        var clock = new Clock(); var first = new Socket(); var second = new Socket();
        var cache = new WorkspaceOptionStreamCache(); var old = new GrowwQuoteRequest("NSE", "FNO", "NIFTYCE");
        var next = new GrowwQuoteRequest("BSE", "FNO", "SENSEXPE");
        cache.SetActive("nifty", [("NSE_FO|1", old)]);
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), new Sockets(first, second), clock, cache);
        using var firstStop = new CancellationTokenSource();
        var running = transport.ConsumeAsync("test-only", _ => { }, firstStop.Token);
        cache.SetActive("nifty", []); cache.SetActive("sensex", [("BSE_FO|2", next)]);
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (first.Sent.Count < 4 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(4, first.Sent.Count);
        using (var unsub = JsonDocument.Parse(first.Sent[2].Bytes))
            Assert.Equal("unsub", unsub.RootElement.GetProperty("method").GetString());
        using (var sub = JsonDocument.Parse(first.Sent[3].Bytes))
            Assert.Equal("BSE_FO|2", sub.RootElement.GetProperty("data").GetProperty("instrumentKeys")[0].GetString());
        firstStop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        using var secondStop = new CancellationTokenSource();
        running = transport.ConsumeAsync("test-only", _ => { }, secondStop.Token);
        Assert.Equal(2, second.Sent.Count);
        using (var sub = JsonDocument.Parse(second.Sent[1].Bytes))
            Assert.Equal("BSE_FO|2", sub.RootElement.GetProperty("data").GetProperty("instrumentKeys")[0].GetString());
        secondStop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public void DecodesOfficialLtpcEnvelopeForBothAndNeverInventsLocalSourceTimes()
    {
        var rows = UpstoxIndexStreamCodec.Decode(Frame(At, All()), At.AddMilliseconds(100));
        Assert.Equal(2, rows.Count);
        Assert.Equal(ExpectedMarkets, rows.Select(q => q.Market).Order());
        Assert.All(rows, q => { Assert.Equal(At, q.SourceAtUtc); Assert.Equal(At.AddMilliseconds(100), q.ReceivedAtUtc); });
        // For an index with no ltt, use broker publication clock, NOT receipt.
        rows = UpstoxIndexStreamCodec.Decode(Frame(At, All(stamp: 0)), At.AddSeconds(1));
        Assert.All(rows, q => Assert.Equal(At, q.SourceAtUtc));
        Assert.Empty(UpstoxIndexStreamCodec.Decode(Frame(At, All(stamp: 0), publication: 0), At));
        Assert.Empty(UpstoxIndexStreamCodec.Decode(Frame(At.AddSeconds(-5), All(stamp: At.AddSeconds(-5).ToUnixTimeMilliseconds())), At));
        Assert.Empty(UpstoxIndexStreamCodec.Decode(Frame(At.AddSeconds(1), All(stamp: At.AddSeconds(1).ToUnixTimeMilliseconds())), At));
        Assert.Empty(UpstoxIndexStreamCodec.Decode(Frame(At, All(), type: 2), At));
    }

    [Fact]
    public void BadPriceOrUnrequestedInstrumentCannotCorruptTheOtherIndex()
    {
        var entries = All(); entries[0] = (entries[0].Key, double.NaN, At.ToUnixTimeMilliseconds());
        var rows = UpstoxIndexStreamCodec.Decode(Frame(At, entries), At);
        Assert.Single(rows);
        Assert.DoesNotContain(rows, q => q.Market == "nifty");
        Assert.Empty(UpstoxIndexStreamCodec.Decode(Frame(At, [("NSE_FO|123", 100, At.ToUnixTimeMilliseconds())]), At));
        Assert.Throws<InvalidDataException>(() => UpstoxIndexStreamCodec.Decode([0], At));
        Assert.Throws<InvalidDataException>(() => UpstoxIndexStreamCodec.Decode([18, 255], At));
        Assert.Throws<InvalidDataException>(() => UpstoxIndexStreamCodec.Decode(new byte[65537], At));
        Assert.Throws<InvalidDataException>(() => UpstoxIndexStreamCodec.Decode(Frame(At, [All()[0], All()[0]]), At));
    }

    [Theory]
    [InlineData("https://feed.upstox.com/secret")]
    [InlineData("wss://feed.upstox.com.evil.test/secret")]
    [InlineData("wss://evilupstox.com/secret")]
    [InlineData("wss://user@feed.upstox.com/secret")]
    [InlineData("wss://feed.upstox.com:8443/secret")]
    [InlineData("wss://feed.upstox.com/secret#fragment")]
    public void RefusesUntrustedAuthorizationTargets(string address)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { status = "success", data = new { authorized_redirect_uri = address } }));
        Assert.Throws<InvalidDataException>(() => UpstoxIndexStreamTransport.AuthorizedAddress(doc.RootElement));
    }

    [Fact]
    public async Task OneBinarySubscriptionAndFragmentedFramesUpdateBothMarketsWithoutAnyBrokerOrdersOrChartReads()
    {
        var clock = new Clock(); using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = new Socket(); var frame = Frame(At, All());
        socket.Enqueue(frame[..7], false); socket.Enqueue(frame[7..], true);
        var factory = new Sockets(socket); var api = new Api(); var rows = new List<WorkspaceIndexQuote>();
        var transport = new UpstoxIndexStreamTransport(new Clients(api), factory, clock);
        await transport.ConsumeAsync("test-only", q => { rows.Add(q); if (rows.Count == 2) stop.Cancel(); }, stop.Token);
        Assert.Equal(2, rows.Count); Assert.Equal(1, factory.Calls); Assert.True(socket.Disposed);
        Assert.Single(socket.Sent); Assert.Equal(WebSocketMessageType.Binary, socket.Sent[0].Type);
        using var subscription = JsonDocument.Parse(socket.Sent[0].Bytes);
        Assert.Equal("sub", subscription.RootElement.GetProperty("method").GetString());
        var data = subscription.RootElement.GetProperty("data"); Assert.Equal("ltpc", data.GetProperty("mode").GetString());
        Assert.Equal(UpstoxIndexStreamCodec.Markets.Keys.Order(), data.GetProperty("instrumentKeys").EnumerateArray().Select(v => v.GetString()).Order());
        Assert.Equal(1, api.Calls); // ONLY the read-only stream authorization endpoint.
    }

    [Fact]
    public async Task ASlowSingleIndexCannotHideBehindOtherTrafficAndPollingRemainsUsable()
    {
        var clock = new Clock(); var cache = new WorkspaceIndexQuoteCache(clock); var socket = new Socket();
        socket.Enqueue(Frame(At, All()), true);
        // A repeated source timestamp four seconds later must not restart the watchdog.
        socket.Enqueue(Frame(At.AddSeconds(4), All()), true, () => clock.Now = At.AddSeconds(4));
        socket.Enqueue(Frame(At.AddSeconds(8), [(All()[0].Key, 150, At.AddSeconds(8).ToUnixTimeMilliseconds())]), true, () =>
        {
            clock.Now = At.AddSeconds(8);
            cache.Observe("sensex", 201, "Groww", clock.Now, clock.Now);
        });
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), new Sockets(socket), clock);
        using var stop = new CancellationTokenSource();
        var running = transport.ConsumeAsync("test-only", q =>
            cache.Observe(q.Market, q.Price, q.Provider, q.SourceAtUtc, q.ReceivedAtUtc), stop.Token);
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (socket.Sent.Count < 3 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(3, socket.Sent.Count);
        using (var refresh = JsonDocument.Parse(socket.Sent[1].Bytes))
        {
            Assert.Equal("unsub", refresh.RootElement.GetProperty("method").GetString());
            var keys = refresh.RootElement.GetProperty("data").GetProperty("instrumentKeys").EnumerateArray().Select(v => v.GetString()).ToArray();
            Assert.Single(keys); Assert.Equal(All()[1].Key, keys[0]);
        }
        Assert.False(socket.Disposed);
        Assert.Equal(201, cache.Read("sensex")!.Price); Assert.Equal("Groww", cache.Read("sensex")!.Provider);
        Assert.Equal(150, cache.Read("nifty")!.Price);
        // An old stream packet cannot overwrite polling recovery for any index.
        foreach (var market in UpstoxIndexStreamCodec.Markets.Values)
        {
            cache.Observe(market, 999, "Upstox stream", At, clock.Now);
            Assert.NotEqual(999, cache.Read(market)!.Price);
        }
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Theory]
    [InlineData("nifty", "NSE", "NIFTYCE")]
    [InlineData("sensex", "BSE", "SENSEXCE")]
    public async Task SilentOptionAloneIsResubscribedWithoutDisconnectingHealthyIndexes(string market, string exchange, string symbol)
    {
        var clock = new Clock(); var cache = new WorkspaceOptionStreamCache(); var socket = new Socket();
        var option = new GrowwQuoteRequest(exchange, "FNO", symbol);
        var optionKey = exchange + "_FO|123";
        cache.SetActive(market, [(optionKey, option)]);
        socket.Enqueue(Frame(At, All()), true);
        socket.Enqueue(Frame(At, [(optionKey, 120, At.ToUnixTimeMilliseconds())]), true);
        socket.Enqueue(Frame(At.AddSeconds(4), [(optionKey, 120, At.ToUnixTimeMilliseconds())]),
            true, () => clock.Now = At.AddSeconds(4));
        socket.Enqueue(Frame(At.AddSeconds(9), All(At.AddSeconds(9).ToUnixTimeMilliseconds())), true,
            () => clock.Now = At.AddSeconds(9));
        using var stop = new CancellationTokenSource();
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), new Sockets(socket), clock, cache);
        var running = transport.ConsumeAsync("test-only", _ => { }, stop.Token);
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (socket.Sent.Count < 4 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(4, socket.Sent.Count);
        using (var retry = JsonDocument.Parse(socket.Sent[2].Bytes))
        {
            Assert.Equal("unsub", retry.RootElement.GetProperty("method").GetString());
            var keys = retry.RootElement.GetProperty("data").GetProperty("instrumentKeys");
            Assert.Single(keys.EnumerateArray()); Assert.Equal(optionKey, keys[0].GetString());
        }
        Assert.False(socket.Disposed);
        Assert.Null(cache.Read(option, clock.Now, At.AddSeconds(-1)));
        stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StuckSubscriptionSendAbortsSocketAndEscalatesForReconnect(int stalledSend)
    {
        var cache = new WorkspaceOptionStreamCache(); var socket = new Socket { StallOnSend = stalledSend };
        cache.SetActive("sensex", [("BSE_FO|1", new("BSE", "FNO", "SENSEXCE"))]);
        var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), new Sockets(socket), new Clock(), cache);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            transport.ConsumeAsync("test-only", _ => { }, deadline.Token).WaitAsync(deadline.Token));
        Assert.False(deadline.IsCancellationRequested); Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task CompleteSilenceTimesOutAndDisposesTheConnection()
    {
        var socket = new Socket(); var transport = new UpstoxIndexStreamTransport(new Clients(new Api()), new Sockets(socket), new Clock());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.ConsumeAsync("test-only", _ => { }, deadline.Token));
        Assert.False(deadline.IsCancellationRequested); Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task RetryAfterIsHonouredAndAuthorizationIsNotFollowedOrRetriedByTheTransport()
    {
        var api = new Api(HttpStatusCode.TooManyRequests); var factory = new Sockets(new Socket());
        var transport = new UpstoxIndexStreamTransport(new Clients(api), factory, new Clock());
        var error = await Assert.ThrowsAsync<IndexStreamRetryException>(() => transport.ConsumeAsync("test-only", _ => { }, default));
        Assert.Equal(TimeSpan.FromSeconds(75), error.Delay); Assert.Equal(1, api.Calls); Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public async Task ReconnectGetsAFreshAuthorizationAndResubscribesBothMarkets()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var first = new Socket(); var second = new Socket();
        first.Enqueue([], true, type: WebSocketMessageType.Close); second.Enqueue(Frame(At, All()), true);
        var api = new Api(); var sockets = new Sockets(first, second);
        var transport = new UpstoxIndexStreamTransport(new Clients(api), sockets, new Clock());
        await Assert.ThrowsAsync<InvalidDataException>(() => transport.ConsumeAsync("test-only", _ => { }, stop.Token));
        var count = 0;
        await transport.ConsumeAsync("test-only", _ => { if (++count == 2) stop.Cancel(); }, stop.Token);
        Assert.Equal(2, api.Calls); Assert.Equal(2, sockets.Calls); Assert.NotEqual(sockets.Addresses[0], sockets.Addresses[1]);
        Assert.Single(first.Sent); Assert.Single(second.Sent); Assert.True(first.Disposed); Assert.True(second.Disposed);
    }

    [Fact]
    public async Task HostedReconnectRecoversBothMarketsThroughTheExistingCacheAndStopsCleanly()
    {
        var clock = new FastClock(); var cache = new WorkspaceIndexQuoteCache(clock); using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var transport = new RecoveringTransport(clock, cache, stop);
        using var service = new UpstoxIndexStreamingService(transport, new UnusedOwner(), Config(), Options.Create(new LiveNiftyOptions { Enabled = true }),
            cache, clock, NullLogger<UpstoxIndexStreamingService>.Instance);
        await service.RunOwnedAsync(stop.Token);
        Assert.Equal(2, transport.Calls);
        Assert.All(UpstoxIndexStreamCodec.Markets.Values, m => { Assert.Equal("Upstox stream", cache.Read(m)!.Provider); Assert.Equal(123, cache.Read(m)!.Price); });
        Assert.Contains(TimeSpan.FromSeconds(1), clock.Delays);
    }

    [Fact]
    public void RecorderMissingCredentialAndDisabledLiveDisplayNeverOpenAStream()
    {
        Assert.False(UpstoxIndexStreamingService.Enabled(Config("ReplayRecorder"), new() { Enabled = true }));
        Assert.False(UpstoxIndexStreamingService.Enabled(Config(credential: null), new() { Enabled = true }));
        Assert.False(UpstoxIndexStreamingService.Enabled(Config(), new() { Enabled = false }));
        Assert.True(UpstoxIndexStreamingService.Enabled(Config(), new() { Enabled = true }));
        Assert.Equal(ExpectedRetrySeconds, Enumerable.Range(1, 7).Select(i => UpstoxIndexStreamingService.RetryDelay(i).TotalSeconds));
    }

    private class Clock : TimeProvider
    { public DateTimeOffset Now = At; public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class FastClock : Clock
    {
        public List<TimeSpan> Delays { get; } = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        { Delays.Add(dueTime); Now += dueTime; return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(5), Timeout.InfiniteTimeSpan); }
    }
    private sealed class UnusedOwner : IWorkspaceIndexStreamOwner
    { public Task RunAsync(Func<CancellationToken, Task> work, CancellationToken token) => throw new InvalidOperationException("Owned-loop fixture only."); }
    private sealed class RecoveringTransport(Clock clock, WorkspaceIndexQuoteCache cache, CancellationTokenSource stop) : IUpstoxIndexStreamTransport
    {
        public int Calls;
        public Task ConsumeAsync(string token, Action<WorkspaceIndexQuote> observe, CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls == 1)
            {
                foreach (var market in UpstoxIndexStreamCodec.Markets.Values) cache.Observe(market, 110, "Groww", clock.Now, clock.Now);
                throw new WebSocketException("fixture disconnected");
            }
            foreach (var market in UpstoxIndexStreamCodec.Markets.Values) observe(new(market, 123, "Upstox stream", clock.Now, clock.Now));
            stop.Cancel(); return Task.CompletedTask;
        }
    }
    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    { public HttpClient CreateClient(string name) { Assert.Equal(UpstoxIndexStreamTransport.ClientName, name); return new(handler, false); } }
    private sealed class Api(HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method); Assert.Equal("https://api.upstox.com/v3/feed/market-data-feed/authorize", request.RequestUri!.AbsoluteUri);
            Assert.Equal("test-only", request.Headers.Authorization!.Parameter); Calls++;
            var result = new HttpResponseMessage(code) { Content = new StringContent(JsonSerializer.Serialize(new
            { status = "success", data = new { authorized_redirect_uri = "wss://feed.upstox.com/market-data-feeder/v3/feeds?code=fixture" + Calls } })) };
            result.Headers.RetryAfter = new(TimeSpan.FromSeconds(75)); return Task.FromResult(result);
        }
    }
    private sealed class Sockets(params Socket[] values) : IUpstoxIndexSocketFactory
    {
        public int Calls; public List<Uri> Addresses { get; } = [];
        public Task<WebSocket> ConnectAsync(Uri address, CancellationToken token) { Addresses.Add(address); return Task.FromResult<WebSocket>(values[Calls++]); }
    }
    private sealed class Socket : WebSocket
    {
        private readonly Channel<(byte[] Bytes, bool End, Action? Before, WebSocketMessageType Type)> frames = Channel.CreateUnbounded<(byte[], bool, Action?, WebSocketMessageType)>();
        public bool Disposed; public int StallOnSend; private int sendCount;
        public List<(byte[] Bytes, WebSocketMessageType Type)> Sent { get; } = [];
        public void Enqueue(byte[] bytes, bool end, Action? before = null, WebSocketMessageType type = WebSocketMessageType.Binary) => frames.Writer.TryWrite((bytes, end, before, type));
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() => Dispose();
        public override void Dispose() { Disposed = true; frames.Writer.TryComplete(); }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        { var frame = await frames.Reader.ReadAsync(cancellationToken); frame.Before?.Invoke(); frame.Bytes.CopyTo(buffer.AsSpan()); return new(frame.Bytes.Length, frame.Type, frame.End); }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        { if (Interlocked.Increment(ref sendCount) == StallOnSend) return new TaskCompletionSource().Task;
          Sent.Add((buffer.ToArray(), messageType)); return Task.CompletedTask; }
    }

    private static (string Key, double Price, long At)[] All(long? stamp = null) => UpstoxIndexStreamCodec.Markets.Keys
        .Select((key, i) => (key, 100d + i, stamp ?? At.ToUnixTimeMilliseconds())).ToArray();
    // Independent minimal protobuf encoder, field numbers from the published schema.
    private static byte[] Frame(DateTimeOffset at, (string Key, double Price, long At)[] entries, int type = 1, long? publication = null)
    {
        using var data = new MemoryStream(); V(data, 8); V(data, (ulong)type);
        foreach (var item in entries)
        {
            using var price = new MemoryStream(); V(price, 9); var number = new byte[8]; BinaryPrimitives.WriteDoubleLittleEndian(number, item.Price); price.Write(number);
            V(price, 16); V(price, (ulong)item.At);
            using var feed = new MemoryStream(); B(feed, 1, price.ToArray());
            using var entry = new MemoryStream(); B(entry, 1, Encoding.UTF8.GetBytes(item.Key)); B(entry, 2, feed.ToArray()); B(data, 2, entry.ToArray());
        }
        V(data, 24); V(data, (ulong)(publication ?? at.ToUnixTimeMilliseconds())); return data.ToArray();
    }
    private static void B(Stream stream, int field, byte[] bytes) { V(stream, (ulong)(field * 8 + 2)); V(stream, (ulong)bytes.Length); stream.Write(bytes); }
    private static void V(Stream stream, ulong value) { while (value >= 128) { stream.WriteByte((byte)(value | 128)); value >>= 7; } stream.WriteByte((byte)value); }
}
