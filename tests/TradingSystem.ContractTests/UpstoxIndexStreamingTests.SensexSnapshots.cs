using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using Binding = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.Binding;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    private sealed class OptionSnapshots : ISensexOptionSnapshots
    {
        public Func<Binding, CancellationToken, Task<GrowwQuote?>>? ReadBook;
        public Func<Binding[], DateTimeOffset, CancellationToken, Task<Dictionary<string, Premium>>>? ReadBars;
        public Task<GrowwQuote?> TradeAsync(Binding b, CancellationToken token) => ReadBook!(b, token);
        public Task<Dictionary<string, Premium>> ClosesAsync(Binding[] b, DateTimeOffset end,
            CancellationToken token) => ReadBars!(b, end, token);
    }

    private static GrowwQuote Book(DateTimeOffset at, decimal price) =>
        new(price, at.ToUnixTimeMilliseconds(), price - .05m, 100, price + .05m, 100, 250, 5000, null)
        { Source = "Upstox", ObservedAtUtc = at };

    private static Binding Strike(int signed)
    {
        var type = signed > 0 ? InstrumentType.CallOption : InstrumentType.PutOption;
        var n = Math.Abs(signed);
        var option = new Instrument(Guid.NewGuid(), "BSE", $"SENSEX26D10{n}{(signed > 0 ? "CE" : "PE")}",
            InstrumentSegment.FuturesAndOptions, type, At.AddHours(-1));
        option.UpdateBrokerMetadata(signed > 0 ? $"1{n}" : $"2{n}", "BSE-" + option.TradingSymbol,
            new(2026,12,10), n, 20, 5);
        return new("BSE_FO|" + option.ExchangeToken, option, signed);
    }

    private sealed class OptionApi(Clock clock, Binding b) : HttpMessageHandler, IHttpClientFactory
    {
        public int Quotes, Bars;
        public bool Unrolled;
        public bool BeforeRoll;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            if (uri.Host == "assets.upstox.com")
            {
                using var buffer = new MemoryStream();
                using (var zip = new GZipStream(buffer, CompressionLevel.Fastest, true))
                    JsonSerializer.Serialize(zip, new[] { new {
                        instrument_key = b.Key, underlying_symbol = "SENSEX", segment = "BSE_FO",
                        expiry = At.AddDays(3).ToUnixTimeMilliseconds(), strike_price = Math.Abs(b.SignedStrike), lot_size = 20,
                        tick_size = 5, instrument_type = b.SignedStrike > 0 ? "CE" : "PE" } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(buffer.ToArray()) });
            }
            Assert.Equal("api.upstox.com", uri.Host);
            Assert.Contains("instrument_key=" + b.Key, Uri.UnescapeDataString(uri.Query), StringComparison.Ordinal);
            object item;
            if (uri.AbsolutePath == "/v3/market-quote/ohlc")
            {
                Bars++;
                Assert.Contains("interval=I1", uri.Query, StringComparison.Ordinal);
                item = new { instrument_token = b.Key, prev_ohlc = new { ts = At.AddMinutes(-1).ToUnixTimeMilliseconds(),
                    open = 107, high = 112, low = 95, close = 109, volume = 330 } };
                if (Unrolled)
                {
                    clock.Now = At.AddMilliseconds(581);
                    item = new { instrument_token = b.Key, last_price = 349.5,
                        prev_ohlc = new { ts = At.AddMinutes(-2).ToUnixTimeMilliseconds() },
                        live_ohlc = new { ts = At.AddMinutes(-1).ToUnixTimeMilliseconds(),
                            open = 358.05, high = 363.3, low = 349.5, close = 349.5, volume = 900 } };
                }
            }
            else
            {
                Assert.Equal("/v3/market-quote/quotes", uri.AbsolutePath);
                Quotes++;
                item = new { instrument_token = b.Key, timestamp = clock.Now, last_price = 102, volume = 3000,
                    last_trade_time = (BeforeRoll ? At.AddMilliseconds(-500) : clock.Now.AddMilliseconds(-15))
                        .ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                    depth = new { buy = new[] { new { price = 101, quantity = 150 } },
                        sell = new[] { new { price = 103, quantity = 120 } } } };
                if (Unrolled)
                {
                    clock.Now = At.AddMilliseconds(Quotes == 1 ? 426 : 879);
                    item = new { instrument_token = b.Key, timestamp = clock.Now, last_price = 349.5, volume = 220480,
                        last_trade_time = At.AddMilliseconds(-887).ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture) };
                }
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content =
                new StringContent(JsonSerializer.Serialize(new { status = "success", data = new { item } })) });
        }
    }

    // Dec 29: actual missing strikes and observed timings, modelled HTTP
    // replies. The broker can roll between the first stamp and the I1 read.
    [Theory]
    [InlineData(82600,1154,false)]
    [InlineData(-82500,1050,false)]
    [InlineData(82400,1157,false)]
    [InlineData(-82400,1148,false)]
    [InlineData(82400,1334,false)]
    [InlineData(82300,1331,false)]
    [InlineData(-82400,1055,false)]
    [InlineData(-82400,1161,false)]
    [InlineData(82800,724,true)]
    [InlineData(82700,725,true)]
    [InlineData(82800,719,true)]
    [InlineData(82500,720,true)]
    [InlineData(82300,723,true)]
    [InlineData(82500,720,true,false)]
    [InlineData(-82200,721,true)]
    public async Task RolledCloseDuringProofWakesTheExactWaitingStrike(int strike, int observedMs,
        bool comparison, bool beforeRoll = true)
    {
        var clock = new Clock { Now = At.AddMilliseconds(530) };
        var contract = Strike(strike);
        using var factory = new OptionApi(clock, contract) { BeforeRoll = beforeRoll };
        using var services = new ServiceCollection().BuildServiceProvider();
        using var client = new UpstoxPaperDataClient(factory, Config(), services.GetRequiredService<IServiceScopeFactory>(),
            new UpstoxPaperQuoteCache(), clock);
        await client.PrepareAsync(default);
        var feed = new SensexContinuationFeed(clock, client);
        feed.Track([contract]);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open,16)!;
        var newer = At.AddMilliseconds(-180);
        feed.Print(contract.Key, newer, clock.Now, Book(newer,109));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var wait = feed.NextClosedPanelAsync(panel, open, 16, new HashSet<int> { strike }, stop.Token, comparison);
        feed.CheckQuietStrikes(At,stop.Token);
        var result = await wait.WaitAsync(stop.Token);
        Assert.NotNull(result);
        Assert.Equal(109,result.Prices[strike][^1].Close);
        Assert.Equal(1,factory.Bars);
        Assert.Equal(1,factory.Quotes);
        Assert.True(clock.Now < At.AddMilliseconds(Math.Min(observedMs, comparison ? 720 : 1000)));
        Assert.DoesNotContain(result.Prices[strike].SkipLast(1), p => p.Valid);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task PostCloseQuotesBracketTheUnrolledNativeCandleEvenWithoutStreamTail(int side)
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var b = Strike(82600 * side);
        using var factory = new OptionApi(clock, b) { Unrolled = true };
        using var services = new ServiceCollection().BuildServiceProvider();
        using var client = new UpstoxPaperDataClient(factory, Config(), services.GetRequiredService<IServiceScopeFactory>(),
            new UpstoxPaperQuoteCache(), clock);
        await client.PrepareAsync(default);
        var feed = new SensexContinuationFeed(clock, client);
        feed.Track([b]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var ready = feed.MissingOptions(At.AddMinutes(-1), b.SignedStrike);
        feed.CheckQuietStrikes(At, stop.Token);
        await ready!.WaitAsync(stop.Token);
        feed.CheckQuietStrikes(At,stop.Token);
        Assert.Equal(349.5m,feed.Snapshot(At.AddMinutes(-16),16)!.Prices[b.SignedStrike][^1].Close);
        Assert.Equal((1,2),(factory.Bars,factory.Quotes));
        Assert.Equal(At.AddMilliseconds(879),clock.Now);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task CatalogBoundRecoveryUsesExactUpstoxCandleAndBook(int side)
    {
        var clock = new Clock { Now = At.AddMilliseconds(110) };
        var b = Strike(side * 82600);
        using var factory = new OptionApi(clock,b);
        using var services = new ServiceCollection().BuildServiceProvider();
        using var client = new UpstoxPaperDataClient(factory, Config(), services.GetRequiredService<IServiceScopeFactory>(),
            new UpstoxPaperQuoteCache(), clock);
        await client.PrepareAsync(default);
        var feed = new SensexContinuationFeed(clock, client);
        feed.Track([b]);
        var first = feed.Snapshot(At.AddMinutes(-16),16)!;
        b = first.Contracts[b.SignedStrike];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var ready = feed.MissingOptions(At.AddMinutes(-1), b.SignedStrike);
        feed.RequestBatch(At, first, [b.SignedStrike], stop.Token);
        await ready!.WaitAsync(stop.Token);
        Assert.Equal(109,feed.Snapshot(At.AddMinutes(-16),16)!.Prices[b.SignedStrike][^1].Close);
        var trace = new SensexContinuationFeed.WatchTrace();
        clock.Now = At.AddMilliseconds(24634);
        await feed.RecoverTradeAsync(b, At, client, trace, stop.Token);
        Assert.Equal(1,trace.BookTrades);
        await feed.RecoverTradeAsync(b, At, client, trace, stop.Token);
        Assert.Equal((1,1),(factory.Bars,factory.Quotes));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void ClosesUseExactPriorMinuteIdentityAndVolume(int side)
    {
        var key = Strike(82600 * side).Key;
        var time = At.AddMinutes(-1).ToUnixTimeMilliseconds();
        var keys = new HashSet<string> { key };
        object Row(string id, long ts, int volume) => new { instrument_token = id,
            prev_ohlc = new { ts, open = 104, high = 110, low = 90, close = 100, volume },
            live_ohlc = new { ts = time + 60000, open = 101, high = 130, low = 100, close = 125, volume = 190 } };
        Dictionary<string,Premium> Parse(object data) => UpstoxPaperDataClient.ParseOptionCloses(
            JsonSerializer.SerializeToElement(new { status = "success", data }), keys, At);
        var valid = Row(key, time, 500);
        Assert.Equal(100, Parse(new { valid })[key].Close);
        Assert.Empty(Parse(new { other = Row(Strike(-82600 * side).Key, time, 500) }));
        Assert.Empty(Parse(new { late = Row(key, time - 60000, 500) }));
        Assert.Empty(Parse(new { forming = Row(key, time + 60000, 500) }));
        Assert.Empty(Parse(new { noTrades = Row(key, time, 0) }));
        Assert.Empty(Parse(new { valid, duplicate = valid }));
    }

    [Theory]
    [InlineData(1, 66)]
    [InlineData(-1, 99)]
    [InlineData(1, 18143)]
    [InlineData(-1, 23990)]
    public async Task MissingComparisonStrikesAreRecoveredTogether(int side, int delay)
    {
        var clock = new FastClock { Now = At.AddMilliseconds(delay) };
        var wake = new NiftyDecisionFeed(clock);
        var keys = new[] { Strike(82400), Strike(-82400), Strike(82600 * side), Strike(82700 * side) };
        var reads = 0;
        var size = 0;
        var source = new OptionSnapshots { ReadBars = (b, _, _) =>
        {
            size = b.Length;
            if (++reads == 1 && delay < 1000) return Task.FromResult(new Dictionary<string,Premium>());
            return Task.FromResult(b.ToDictionary(x => x.Key, _ => new Premium(100, 110, 91, 107, 900, 0)));
        }};
        var feed = new SensexContinuationFeed(clock, source, wake);
        feed.Track(keys);
        var start = At.AddMinutes(-1);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open, 16)!;
        feed.Bar(keys[2].Key, start, At.AddSeconds(-1), new(100, 110, 90, 109, 500, 421));
        var ready = feed.MissingOptions(start, keys[2].SignedStrike);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        feed.RequestBatch(At, panel, [keys[2].SignedStrike], stop.Token);
        await ready!.WaitAsync(stop.Token);
        if (delay >= 4000) Assert.True(await wake.WaitSensexAsync(stop.Token));
        var result = feed.Snapshot(open, 16)!;
        Assert.Equal(4, size);
        Assert.Equal(delay < 1000 ? 2 : 1, reads);
        Assert.All(result.Prices.Values, x => Assert.Equal(107, x[^1].Close));
        Assert.Equal(421, result.Prices[keys[2].SignedStrike][^1].Oi);
        Assert.Equal(4, feed.BatchReport(At)!.Recovered);
        if (delay < 1000) Assert.True(clock.Now < At.AddSeconds(1));
    }

    [Theory]
    [InlineData("streamWins")]
    [InlineData("roll")]
    [InlineData("disconnect")]
    [InlineData("expired")]
    public async Task BatchOnlyAppliesToTheOriginalGeneration(string race)
    {
        var clock = new Clock { Now = At.AddSeconds(48) };
        var b = Strike(-82600);
        var source = new OptionSnapshots();
        var feed = new SensexContinuationFeed(clock, source);
        feed.Track([b]);
        source.ReadBars = (_, _, _) =>
        {
            if (race == "streamWins") feed.Bar(b.Key, At.AddMinutes(-1), clock.Now, new(101,106,97,103,200,0));
            if (race == "roll") { feed.Track([]); feed.Track([b]); }
            if (race == "disconnect") feed.Disconnect();
            if (race == "expired") clock.Now = At.AddMinutes(1);
            return Task.FromResult(new Dictionary<string,Premium> { [b.Key] = new(100,110,92,105,1000,0) });
        };
        feed.RequestBatch(At, null, [b.SignedStrike], default);
        Assert.Equal(0,feed.BatchReport(At)!.Recovered);
        Assert.Equal(race == "streamWins" ? 103 : 0,feed.Snapshot(At.AddMinutes(-16),16)!.Prices[b.SignedStrike][^1].Close);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("crossed")]
    [InlineData("future")]
    [InlineData("old")]
    [InlineData("reconnect")]
    [InlineData("streamFirst")]
    [InlineData("deadline")]
    [InlineData("rebind")]
    [InlineData("cancel")]
    public async Task LateBackupCannotOverrideTheActiveBook(string scenario)
    {
        var clock = new Clock { Now = At.AddSeconds(3) };
        var feed = new SensexContinuationFeed(clock);
        var b = Strike(-82600);
        feed.Track([b]);
        b = feed.Snapshot(At.AddMinutes(-16),16)!.Contracts[b.SignedStrike];
        var previous = At.AddSeconds(2);
        feed.Print(b.Key, previous, previous, Book(previous, 100));
        using var stop = new CancellationTokenSource();
        var answer = new TaskCompletionSource<GrowwQuote?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backup = new OptionSnapshots { ReadBook = (_, _) => answer.Task };
        var trace = new SensexContinuationFeed.WatchTrace();
        var task = feed.RecoverTradeAsync(b, At, backup, trace, stop.Token);
        var quote = Book(clock.Now, 108);
        switch (scenario)
        {
            case "duplicate": quote = Book(previous, 103); break;
            case "crossed": quote = quote with { OfferPrice = 90 }; break;
            case "future": quote = Book(clock.Now.AddMilliseconds(1), 106); break;
            case "old": quote = Book(At, 101); break;
            case "reconnect": feed.Disconnect(); break;
            case "streamFirst": feed.Print(b.Key, clock.Now, clock.Now, Book(clock.Now, 109)); break;
            case "deadline": clock.Now = At.AddMinutes(1); break;
            case "rebind": feed.Track([]); feed.Track([b]); break;
            case "cancel": stop.Cancel(); break;
        }
        answer.SetResult(quote);
        await task;
        Assert.Equal(1,trace.BookReads);
        Assert.Equal(0,trace.BookTrades);
    }
}
