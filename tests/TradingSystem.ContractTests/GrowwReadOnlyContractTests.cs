using System.Net;
using System.Text;
using System.Globalization;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class GrowwReadOnlyContractTests
{
    [Theory]
    [InlineData("same")]
    [InlineData("changed")]
    [InlineData("weak")]
    [InlineData("unconfirmed")]
    [InlineData("corrupt")]
    [InlineData("yesterday")]
    [InlineData("offline")]
    public async Task RestartRequiresStrongSameDayServerVerification(string mode)
    {
        var dir = Directory.CreateTempSubdirectory("groww-restart-");
        try
        {
            var cache = new GrowwSessionInstruments(dir.FullName,
                new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
            var day = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(330)).DateTime);
            var url = new GrowwOptions().InstrumentMasterUrl;
            var nifty = Instrument("111", "NIFTY", null, "IDX");
            var sensex = Instrument("222", "SENSEX", null, "IDX") with { Exchange = "BSE" };
            await cache.StoreAsync(mode == "yesterday" ? day.AddDays(-1) : day,
                new(url, "\"v1\"", 500, [nifty, sensex]), default);
            if (mode == "corrupt") await File.WriteAllBytesAsync(
                Path.Combine(dir.FullName,"data","groww-instruments.v1"), [0,1,2]);
            var calls = 0;
            using var gateway = CreateGateway(request =>
            {
                ++calls;
                if (mode is "corrupt" or "yesterday" || calls == 2)
                    Assert.Empty(request.Headers.IfNoneMatch);
                else Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                if (mode == "offline") throw new HttpRequestException();
                if (mode == "changed" || calls == 2 || mode is "corrupt" or "yesterday")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Headers = { ETag = new("\"v2\"") },
                        Content = new StringContent("exchange,exchange_token,trading_symbol,groww_symbol,name,instrument_type,segment,series,isin,underlying_symbol,underlying_exchange_token,expiry_date,strike_price,lot_size,tick_size,freeze_quantity,is_reserved,buy_allowed,sell_allowed\r\nNSE,333,NIFTY,NSE-NIFTY,Nifty 50,IDX,CASH,,NIFTY,,,,,,,,,0,0\r\n")
                    };
                return new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Headers = { ETag = mode == "unconfirmed" ? null : new("\"v1\"", mode == "weak") }
                };
            });
            if (mode == "offline")
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => gateway.TradingMasterAsync(cache, default));
                return;
            }
            var result = await gateway.TradingMasterAsync(cache, default);
            Assert.Equal(mode == "same" ? 500 : 1, result.Count);
            Assert.Equal(mode == "same" ? "111" : "333", result.Rows[0].ExchangeToken);
            Assert.Equal(mode is "weak" or "unconfirmed" ? 2 : 1, calls);
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class SlowHistory : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<long> Starts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Starts.Add(Environment.TickCount64);
            if (request.RequestUri!.AbsolutePath.Contains("historical", StringComparison.Ordinal))
            {
                await Release.Task.WaitAsync(token);
                return Json(HttpStatusCode.OK, """
                    {"status":"SUCCESS","payload":{"candles":[],"closing_price":null,"interval_in_minutes":1}}
                    """);
            }
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"last_price":122.5,"last_trade_time":1764215100}}
                """);
        }
    }

    [Fact]
    public async Task DelayedNiftyHistoryDoesNotBlockSensexOrBypassSharedSpacing()
    {
        using var handler = new SlowHistory();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.groww.in/") };
        using var gateway = new GrowwReadOnlyGateway(new StubHttpClientFactory(client),
            new StubTokenProvider(), Options.Create(new GrowwOptions()));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var at = new DateTimeOffset(2026, 12, 7, 6, 0, 0, TimeSpan.Zero);
        var history = gateway.GetHistoricalCandlesAsync(
            new("NSE", "FNO", "NSE-NIFTY26DECFUT", at.AddMinutes(-1), at, "1minute"), timeout.Token);
        try
        {
            var quote = await gateway.GetQuoteAsync(new("BSE", "CASH", "SENSEX"), timeout.Token);
            Assert.Equal(122.5m, quote.LastPrice);
            Assert.False(history.IsCompleted);
            Assert.Equal(2, handler.Starts.Count);
            Assert.True(handler.Starts[1] - handler.Starts[0] >= 190);
        }
        finally
        {
            handler.Release.TrySetResult();
            await history;
        }
    }

    [Theory]
    [InlineData("NSE", "NIFTY")]
    [InlineData("NSE", "BANKNIFTY")]
    [InlineData("BSE", "SENSEX")]
    public async Task HistoricalOptionsRetainValidCandlesWhenOptionalClosingPriceIsNull(string exchange, string underlying)
    {
        using var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"candles":[["2025-11-27T09:15:00",100,102,99,101,150,2000]],"closing_price":null,"interval_in_minutes":1}}
            """));
        var start = new DateTimeOffset(2025, 11, 27, 9, 15, 0, TimeSpan.FromHours(5.5));
        var history = await gateway.GetHistoricalCandlesAsync(new(exchange, "FNO", underlying + "TESTCE",
            start, start.AddMinutes(1), "1minute"), CancellationToken.None);
        Assert.Null(history.ClosingPrice); // Missing metadata is not a manufactured price.
        var candle = Assert.Single(history.Candles);
        Assert.Equal(101m, candle.Close);
        Assert.Equal(1, history.IntervalInMinutes);
    }

    [Fact]
    public async Task ProfileMapsOfficialResponseAndRequiredHeaders()
    {
        HttpRequestMessage? captured = null;
        var gateway = CreateGateway(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"vendor_user_id":"vendor-1","ucc":"924189","nse_enabled":true,"bse_enabled":false,"ddpi_enabled":false,"active_segments":["CASH","FNO"]}}
                """);
        });

        var profile = await gateway.GetUserProfileAsync(CancellationToken.None);

        Assert.Equal("vendor-1", profile.VendorUserId);
        Assert.Equal(["CASH", "FNO"], profile.ActiveSegments);
        Assert.Equal("Bearer", captured!.Headers.Authorization!.Scheme);
        Assert.Equal("test-token", captured.Headers.Authorization.Parameter);
        Assert.Equal("1.0", Assert.Single(captured.Headers.GetValues("X-API-VERSION")));
        Assert.Equal("/v1/user/detail", captured.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task QuoteUsesDocumentedQueryAndMapsOpenInterest()
    {
        HttpRequestMessage? captured = null;
        var gateway = CreateGateway(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"last_price":24500.25,"last_trade_time":1746174479582,"last_trade_quantity":65,"bid_price":24500.2,"bid_quantity":50,"offer_price":24500.3,"offer_quantity":25,"volume":1000,"open_interest":2000,"oi_day_change":100}}
                """);
        });

        var quote = await gateway.GetQuoteAsync(
            new GrowwQuoteRequest("NSE", "FNO", "NIFTY25AUGFUT"),
            CancellationToken.None);

        Assert.Equal(24500.25m, quote.LastPrice);
        Assert.Equal(2000m, quote.OpenInterest);
        Assert.Contains("exchange=NSE", captured!.RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("segment=FNO", captured.RequestUri.Query, StringComparison.Ordinal);
        Assert.Contains("trading_symbol=NIFTY25AUGFUT", captured.RequestUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DuplicateQuoteRequestsShareFreshBrokerResponse()
    {
        var requests = 0;
        var gateway = CreateGateway(_ =>
        {
            Interlocked.Increment(ref requests);
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"last_price":24500.25,"last_trade_time":1746174479582,"bid_price":24500.2,"bid_quantity":50,"offer_price":24500.3,"offer_quantity":25,"volume":1000,"open_interest":2000,"oi_day_change":100}}
                """);
        });
        var request = new GrowwQuoteRequest("NSE", "FNO", "NIFTY25AUGFUT");

        var quotes = await Task.WhenAll(
            gateway.GetQuoteAsync(request, CancellationToken.None),
            gateway.GetQuoteAsync(request, CancellationToken.None),
            gateway.GetQuoteAsync(request, CancellationToken.None));

        Assert.All(quotes, quote => Assert.Equal(24500.25m, quote.LastPrice));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task NestedDocumentedDepthMapsBestExecutableSidesWithoutAnotherRequest()
    {
        var calls = 0;
        var gateway = CreateGateway(_ =>
        {
            calls++;
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"last_price":20,"last_trade_time":1746174479582,
                 "depth":{"buy":[{"price":19.5,"quantity":100},{"price":19.8,"quantity":200},{"price":25,"quantity":0}],
                          "sell":[{"price":21,"quantity":100},{"price":20.2,"quantity":300},{"price":0,"quantity":50}]}}}
                """);
        });
        var quote = await gateway.GetQuoteAsync(new("NSE", "FNO", "NIFTY-CE"), CancellationToken.None);
        Assert.Equal(19.8m, quote.BidPrice);
        Assert.Equal(200, quote.BidQuantity);
        Assert.Equal(20.2m, quote.OfferPrice);
        Assert.Equal(300, quote.OfferQuantity);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExplicitWithdrawnTopLevelSideIsNotReplacedByAnApparentlyHealthyNestedBook()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"last_price":20,"bid_price":0,"offer_price":0,
             "depth":{"buy":[{"price":19.8,"quantity":200}],"sell":[{"price":20.2,"quantity":300}]}}}
            """));
        var quote = await gateway.GetQuoteAsync(new("NSE", "FNO", "NIFTY-CE"), CancellationToken.None);
        Assert.Equal(0, quote.BidPrice);
        Assert.Equal(0, quote.OfferPrice);
        Assert.Null(quote.BidQuantity);
        Assert.Null(quote.OfferQuantity);
    }

    [Fact]
    public async Task OptionChainUsesOfficialEndpointAndMapsOiVolumeAndGreeks()
    {
        HttpRequestMessage? captured = null;
        var gateway = CreateGateway(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"underlying_ltp":24525.5,"strikes":{"24500":{"CE":{"greeks":{"delta":0.55,"gamma":0.002,"theta":-8.1,"vega":13.2,"rho":2.7,"iv":12.4},"trading_symbol":"NIFTY26AUG24500CE","ltp":105.5,"open_interest":12000,"volume":45000},"PE":{"greeks":{"delta":-0.45,"gamma":0.002,"theta":-7.9,"vega":13.1,"rho":-2.2,"iv":13.0},"trading_symbol":"NIFTY26AUG24500PE","ltp":80.5,"open_interest":15000,"volume":52000}}}}}
                """);
        });

        var chain = await gateway.GetOptionChainAsync(
            new GrowwOptionChainRequest("NSE", "NIFTY", new DateOnly(2026, 8, 25)),
            CancellationToken.None);

        var strike = Assert.Single(chain.Strikes);
        Assert.Equal(24525.5m, chain.UnderlyingLastPrice);
        Assert.Equal(12000m, strike.Call!.OpenInterest);
        Assert.Equal(52000m, strike.Put!.Volume);
        Assert.Equal(12.4m, strike.Call.Greeks!.ImpliedVolatility);
        Assert.Equal("/v1/option-chain/exchange/NSE/underlying/NIFTY", captured!.RequestUri!.AbsolutePath);
        Assert.Contains("expiry_date=2026-08-25", captured.RequestUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommodityQuoteUsesDocumentedLtpEndpointDirectly()
    {
        var requests = new List<Uri>();
        var gateway = CreateGateway(request =>
        {
            requests.Add(request.RequestUri!);
            return Json(HttpStatusCode.OK,
                """{"status":"SUCCESS","payload":{"MCX_NATGASMINI25SEP26FUT":281.40}}""");
        });

        var quote = await gateway.GetQuoteAsync(
            new GrowwQuoteRequest("MCX", "COMMODITY", "NATGASMINI25SEP26FUT"),
            CancellationToken.None);

        Assert.Equal(281.40m, quote.LastPrice);
        Assert.Null(quote.LastTradeTimeEpochMilliseconds);
        var request = Assert.Single(requests);
        Assert.Equal("/v1/live-data/ltp", request.AbsolutePath);
        Assert.Contains("segment=COMMODITY", request.Query, StringComparison.Ordinal);
        Assert.Contains("exchange_symbols=MCX_NATGASMINI25SEP26FUT", request.Query,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CashIndexQuoteAllowsNullLastTradeTime()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"last_price":24500.25,"last_trade_time":null,"bid_price":null,"bid_quantity":null,"offer_price":null,"offer_quantity":null,"volume":null,"open_interest":null,"oi_day_change":null}}
            """));

        var quote = await gateway.GetQuoteAsync(
            new GrowwQuoteRequest("NSE", "CASH", "NIFTY"),
            CancellationToken.None);

        Assert.Equal(24500.25m, quote.LastPrice);
        Assert.Null(quote.LastTradeTimeEpochMilliseconds);
    }

    [Fact]
    public async Task HistoricalCandlesMapSevenFieldOfficialShape()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"candles":[["2025-09-24T10:30:00",245.95,246.15,245.05,245.6,735060,1200]],"closing_price":245.6,"interval_in_minutes":5}}
            """));

        var result = await gateway.GetHistoricalCandlesAsync(
            new GrowwHistoricalCandleRequest(
                "NSE", "FNO", "NSE-NIFTY-25Sep25-FUT",
                DateTimeOffset.Parse("2025-09-24T05:00:00Z", CultureInfo.InvariantCulture),
                DateTimeOffset.Parse("2025-09-24T06:00:00Z", CultureInfo.InvariantCulture),
                "5minute"),
            CancellationToken.None);

        var candle = Assert.Single(result.Candles);
        Assert.Equal(735060, candle.Volume);
        Assert.Equal(1200m, candle.OpenInterest);
        Assert.Equal(5, result.IntervalInMinutes);
    }

    [Fact]
    public async Task HistoricalExpiryDiscoveryUsesOfficialReadOnlyEndpoint()
    {
        HttpRequestMessage? captured = null;
        var gateway = CreateGateway(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"expiries":["2026-11-03","2026-11-10","2026-11-03"]}}
                """);
        });

        var expiries = await gateway.GetHistoricalExpiriesAsync(
            "NSE", "NIFTY", 2026, 11, CancellationToken.None);

        Assert.Equal([new DateOnly(2026, 11, 3), new DateOnly(2026, 11, 10)], expiries);
        Assert.Equal("/v1/historical/expiries", captured!.RequestUri!.AbsolutePath);
        Assert.Contains("underlying_symbol=NIFTY", captured.RequestUri.Query, StringComparison.Ordinal);
        Assert.Contains("month=11", captured.RequestUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HistoricalContractDiscoveryUsesOfficialReadOnlyEndpoint()
    {
        HttpRequestMessage? captured = null;
        var gateway = CreateGateway(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"contracts":["NSE-NIFTY-03Nov26-22000-PE","NSE-NIFTY-03Nov26-22000-CE"]}}
                """);
        });

        var contracts = await gateway.GetHistoricalContractsAsync(
            "NSE", "NIFTY", new DateOnly(2026, 11, 3), CancellationToken.None);

        Assert.Equal(2, contracts.Count);
        Assert.Equal("/v1/historical/contracts", captured!.RequestUri!.AbsolutePath);
        Assert.Contains("expiry_date=2026-11-03", captured.RequestUri.Query, StringComparison.Ordinal);
        Assert.All(contracts, value => Assert.StartsWith("NSE-NIFTY-03Nov26-", value));
    }

    [Fact]
    public async Task VolumeAuditDoesNotCountNullAsZeroOrRequestNewAccess()
    {
        using var gateway = CreateGateway(request =>
        {
            Assert.Equal("audit-session", request.Headers.Authorization?.Parameter);
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"candles":[
                ["2026-12-30T12:37:00",82003,82003,82003,82003,null],
                ["2026-12-30T12:38:00",82003,82003,82003,82003,0]],
                "closing_price":82003,"interval_in_minutes":1}}
                """);
        });
        var end = new DateTimeOffset(2026,12,30,7,9,0,TimeSpan.Zero);
        var rows = await gateway.ReadVolumeHistoryAsync(new("BSE", "FNO", "BSE-SENSEX-31Dec26-FUT",
            end.AddMinutes(-2), end, "1minute"), "audit-session", CancellationToken.None);
        Assert.Equal("2026-12-30T12:38:00", Assert.Single(rows.Candles).SourceTimestamp);
    }

    [Fact]
    public async Task HistoricalFuturesCandleAllowsNullVolumeAndFailsClosedDownstream()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"candles":[["2026-08-04T09:39:00",24500.0,24501.0,24499.0,24500.5,null,1200]],"closing_price":24500.5,"interval_in_minutes":1}}
            """));

        var result = await gateway.GetHistoricalCandlesAsync(
            new GrowwHistoricalCandleRequest(
                "NSE", "FNO", "NSE-NIFTY-26Aug26-FUT",
                DateTimeOffset.Parse("2026-08-04T04:00:00Z", CultureInfo.InvariantCulture),
                DateTimeOffset.Parse("2026-08-04T04:10:00Z", CultureInfo.InvariantCulture),
                "1minute"),
            CancellationToken.None);

        var candle = Assert.Single(result.Candles);
        Assert.Equal(0, candle.Volume);
        Assert.True(candle.VolumeOmitted);
        Assert.Equal(1200m, candle.OpenInterest);
    }

    [Fact]
    public async Task HistoricalFuturesResponseAllowsRowsWithOmittedTrailingOpenInterest()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"candles":[["2026-08-04T09:40:00",24500.0,24501.0,24499.0,24500.5,150],["2026-08-04T09:41:00",24500.5,24502.0,24500.0,24501.5,175,1250]],"closing_price":24501.5,"interval_in_minutes":1}}
            """));

        var result = await gateway.GetHistoricalCandlesAsync(
            new GrowwHistoricalCandleRequest(
                "NSE", "FNO", "NSE-NIFTY-26Aug26-FUT",
                DateTimeOffset.Parse("2026-08-04T04:00:00Z", CultureInfo.InvariantCulture),
                DateTimeOffset.Parse("2026-08-04T04:15:00Z", CultureInfo.InvariantCulture),
                "1minute"),
            CancellationToken.None);

        Assert.Equal(2, result.Candles.Count);
        Assert.Null(result.Candles[0].OpenInterest);
        Assert.Equal(1250m, result.Candles[1].OpenInterest);
    }

    [Fact]
    public async Task HistoricalFuturesCandleAllowsWholeDecimalVolumeRepresentation()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"candles":[["2026-08-04T09:40:00",24500.0,24501.0,24499.0,24500.5,150.0,1200.0]],"closing_price":24500.5,"interval_in_minutes":1}}
            """));

        var result = await gateway.GetHistoricalCandlesAsync(
            new GrowwHistoricalCandleRequest(
                "NSE", "FNO", "NSE-NIFTY-26Aug26-FUT",
                new DateTimeOffset(2026, 8, 4, 4, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 8, 4, 4, 15, 0, TimeSpan.Zero),
                "1minute"),
            CancellationToken.None);

        Assert.Equal(150, Assert.Single(result.Candles).Volume);
    }

    [Fact]
    public async Task HistoricalFuturesResponseSkipsIncompleteFormingRows()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"candles":[["2026-08-04T09:39:00",24500.0,24501.0,24499.0,24500.5,150,1200],["2026-08-04T09:40:00",null,null,null,null,null,null]],"closing_price":24500.5,"interval_in_minutes":1}}
            """));

        var result = await gateway.GetHistoricalCandlesAsync(
            new GrowwHistoricalCandleRequest(
                "NSE", "FNO", "NSE-NIFTY-26Aug26-FUT",
                new DateTimeOffset(2026, 8, 4, 4, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 8, 4, 4, 15, 0, TimeSpan.Zero),
                "1minute"),
            CancellationToken.None);

        Assert.Single(result.Candles);
        Assert.Equal("2026-08-04T09:39:00", result.Candles[0].SourceTimestamp);
    }

    [Fact]
    public async Task HistoricalFuturesResponseWithOnlyIncompleteRowsFailsClosed()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.OK, """
            {"status":"SUCCESS","payload":{"candles":[["2026-08-04T09:40:00",null,null,null,null,null,null]],"closing_price":24500.5,"interval_in_minutes":1}}
            """));

        var exception = await Assert.ThrowsAsync<GrowwApiException>(() =>
            gateway.GetHistoricalCandlesAsync(
                new GrowwHistoricalCandleRequest(
                    "NSE", "FNO", "NSE-NIFTY-26Aug26-FUT",
                    new DateTimeOffset(2026, 8, 4, 4, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 8, 4, 4, 15, 0, TimeSpan.Zero),
                    "1minute"),
                CancellationToken.None));

        Assert.Equal("MALFORMED_RESPONSE", exception.ErrorCode);
    }

    [Fact]
    public async Task ApiFailurePreservesDocumentedCodeWithoutLeakingToken()
    {
        var gateway = CreateGateway(_ => Json(HttpStatusCode.Unauthorized, """
            {"status":"FAILURE","error":{"code":"GA005","message":"Not authorised","metadata":null}}
            """));

        var exception = await Assert.ThrowsAsync<GrowwApiException>(() =>
            gateway.GetUserProfileAsync(CancellationToken.None));

        Assert.Equal("GA005", exception.ErrorCode);
        Assert.Equal(401, exception.StatusCode);
        Assert.DoesNotContain("test-token", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RateLimitAndMalformedPayloadFailClosed()
    {
        var throttled = CreateGateway(_ => Json(HttpStatusCode.TooManyRequests, "{}"));
        var malformed = CreateGateway(_ => Json(HttpStatusCode.OK, "{not-json"));

        var throttleException = await Assert.ThrowsAsync<GrowwApiException>(() =>
            throttled.GetUserProfileAsync(CancellationToken.None));
        var malformedException = await Assert.ThrowsAsync<GrowwApiException>(() =>
            malformed.GetUserProfileAsync(CancellationToken.None));

        Assert.Equal(429, throttleException.StatusCode);
        Assert.Equal("MALFORMED_RESPONSE", malformedException.ErrorCode);
    }

    [Fact]
    public async Task InstrumentCsvSupportsQuotedFieldsAndOfficialColumns()
    {
        const string csv = "exchange,exchange_token,trading_symbol,groww_symbol,name,instrument_type,segment,series,isin,underlying_symbol,underlying_exchange_token,expiry_date,strike_price,lot_size,tick_size,freeze_quantity,is_reserved,buy_allowed,sell_allowed\r\n" +
                           "NSE,26000,NIFTY,NSE-NIFTY,\"Nifty, 50\",IDX,CASH,,,,,,,1,0.05,,0,1,1\r\n";
        var gateway = CreateGateway(request =>
            request.RequestUri!.Host.Contains("assets", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(csv, Encoding.UTF8, "text/csv")
                }
                : throw new InvalidOperationException());

        var instrument = Assert.Single(
            await gateway.GetInstrumentMasterAsync(CancellationToken.None));

        Assert.Equal("NSE-NIFTY", instrument.GrowwSymbol);
        Assert.Equal(0.05m, instrument.TickSize);
        Assert.True(instrument.BuyAllowed);
    }

    [Fact]
    public async Task InstrumentCsvSkipsMalformedUnrelatedRowAndRetainsNifty()
    {
        const string header = "exchange,exchange_token,trading_symbol,groww_symbol,name,instrument_type,segment,series,isin,underlying_symbol,underlying_exchange_token,expiry_date,strike_price,lot_size,tick_size,freeze_quantity,is_reserved,buy_allowed,sell_allowed\r\n";
        var malformed = string.Join(',',
            ["NSE", "99999", "BROKEN", "NSE-BROKEN", "Broken", "EQ", "CASH", "EQ", "", "", "", "", "", "oops", "0.05", "", "0", "1", "1"]) + "\r\n";
        var nifty = string.Join(',',
            ["NSE", "NIFTY", "NIFTY", "NSE-NIFTY", "Nifty 50", "IDX", "CASH", "", "NIFTY", "", "", "", "", "", "", "", "", "0", "0"]) + "\r\n";
        var gateway = CreateGateway(request =>
            request.RequestUri!.Host.Contains("assets", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(header + malformed + nifty, Encoding.UTF8, "text/csv")
                }
                : throw new InvalidOperationException());

        var instruments = await gateway.GetInstrumentMasterAsync(CancellationToken.None);

        var instrument = Assert.Single(instruments);
        Assert.Equal("NIFTY", instrument.TradingSymbol);
        Assert.Null(instrument.LotSize);
        Assert.Null(instrument.TickSize);
    }

    [Fact]
    public void InstrumentSynchronizationDeduplicatesKeysFromOfficialMaster()
    {
        var records = new[]
        {
            Instrument("14224", "IMC1", "INE00QS24027"),
            Instrument("14219", "IMC1", "INE00QS24043"),
            Instrument("NIFTY", "NIFTY", null, "IDX")
        };

        var selected = GrowwInstrumentSynchronizer.SelectSupportedUniqueRecords(records);

        Assert.Equal(2, selected.Count);
        Assert.Equal("14219", Assert.Single(selected, value => value.TradingSymbol == "IMC1").ExchangeToken);
        Assert.Contains(selected, value => value.TradingSymbol == "NIFTY");
    }

    [Fact]
    public void InstrumentSynchronizationIncludesNiftyIndexFutureCallsAndPutsOnly()
    {
        var records = new[]
        {
            Instrument("NIFTY", "NIFTY", null, "IDX"),
            new GrowwInstrumentRecord("NSE", "101", "NIFTY26AUG25000CE", "NSE-NIFTY-CE",
                "CE", "FNO", null, "NIFTY", "2026-08-06", 25000m, 75, 0.05m, true, true),
            new GrowwInstrumentRecord("NSE", "102", "NIFTY26AUG25000PE", "NSE-NIFTY-PE",
                "PE", "FNO", null, "NIFTY", "2026-08-06", 25000m, 75, 0.05m, true, true),
            new GrowwInstrumentRecord("NSE", "104", "NIFTY26AUGFUT", "NSE-NIFTY-27Aug26-FUT",
                "FUT", "FNO", null, "NIFTY", "2026-08-27", null, 75, 0.05m, true, true),
            new GrowwInstrumentRecord("NSE", "103", "BANKNIFTY26AUG50000CE", "NSE-BANKNIFTY-CE",
                "CE", "FNO", null, "BANKNIFTY", "2026-08-06", 50000m, 30, 0.05m, true, true)
        };

        var selected = GrowwInstrumentSynchronizer.SelectRequiredNiftyRecords(records);

        Assert.Equal(4, selected.Count);
        Assert.Contains(selected, value => value.InstrumentType == "FUT");
        Assert.DoesNotContain(selected, value => value.UnderlyingSymbol == "BANKNIFTY");
    }

    [Fact]
    public void NarrowMasterLookupPreservesCompetingTokensAndEligibility()
    {
        var ce = new GrowwInstrumentRecord("BSE", "2", "EXAMPLE", "BSE-EXAMPLE", "CE", "FNO",
            null, "SENSEX", "2026-08-27", 80000m, 20, 0.05m, true, true);
        var records = new[] { ce, ce with { ExchangeToken = "1", UnderlyingSymbol = "OTHER" },
            Instrument("1", "NIFTY", null, "IDX"), Instrument("2", "NIFTY", null, "IDX") };
        var selected = GrowwInstrumentSynchronizer.SelectRequiredTradingRecords(records);
        Assert.Equal(records[2], Assert.Single(selected));
    }

    [Fact]
    public void InstrumentSynchronizationIncludesSensexAndNaturalGasMiniUsingOfficialIdentifiers()
    {
        var records = new[]
        {
            Instrument("NIFTY", "NIFTY", null, "IDX"),
            new GrowwInstrumentRecord("BSE", "1", "SENSEX", "BSE-SENSEX", "IDX", "CASH",
                null, null, null, null, null, null, true, true),
            new GrowwInstrumentRecord("BSE", "2", "SENSEX26AUG80000CE", "BSE-SENSEX-26Aug26-80000-CE",
                "CE", "FNO", null, "SENSEX", "2026-08-27", 80000m, 20, 0.05m, true, true),
            new GrowwInstrumentRecord("NSE", "5", "BANKNIFTY", "NSE-BANKNIFTY", "IDX", "CASH",
                null, null, null, null, null, null, true, true),
            new GrowwInstrumentRecord("NSE", "6", "BANKNIFTY26NOV40200CE", "NSE-BANKNIFTY-23Nov26-40200-CE",
                "CE", "FNO", null, "BANKNIFTY", "2026-11-23", 40200m, 30, .05m, true, true),
            new GrowwInstrumentRecord("BSE", "7", "OTHERINDEX", "BSE-OTHERINDEX", "IDX", "CASH",
                null, null, null, null, null, null, true, true),
            new GrowwInstrumentRecord("BSE", "8", "OTHERINDEX26NOV58700CE", "BSE-OTHERINDEX-26Nov26-58700-CE",
                "CE", "FNO", null, "OTHERINDEX", "2026-11-26", 58700m, 30, .05m, true, true),
            new GrowwInstrumentRecord("MCX", "3", "NATGASMINI26AUG26FUT", "MCX-NATGASMINI-26Aug26-FUT",
                "FUT", "COMMODITY", null, "NATGASMINI", "2026-08-26", null, 250, 10m, true, true),
            new GrowwInstrumentRecord("MCX", "4", "NATURALGAS26AUG26FUT", "MCX-NATURALGAS-26Aug26-FUT",
                "FUT", "COMMODITY", null, "NATURALGAS", "2026-08-26", null, 1250, 10m, true, true)
        };

        var selected = GrowwInstrumentSynchronizer.SelectRequiredTradingRecords(records);

        Assert.Contains(selected, value => value.TradingSymbol == "SENSEX");
        Assert.Contains(selected, value => value.TradingSymbol == "SENSEX26AUG80000CE");
        Assert.DoesNotContain(selected, value => value.TradingSymbol.StartsWith("BANKNIFTY", StringComparison.Ordinal));
        Assert.DoesNotContain(selected, value => value.TradingSymbol.StartsWith("OTHERINDEX", StringComparison.Ordinal));
        Assert.Contains(selected, value => value.TradingSymbol == "NATGASMINI26AUG26FUT" && value.LotSize == 250);
        Assert.DoesNotContain(selected, value => value.TradingSymbol == "NATURALGAS26AUG26FUT");
    }

    [Fact]
    public void HistoricalCandleTimestampsAreInterpretedAsAsiaKolkata()
    {
        var utc = GrowwHistoricalCandleImporter.ParseIndiaTimestamp("2026-08-03T09:15:00");

        Assert.Equal(DateTimeOffset.Parse("2026-08-03T03:45:00Z", CultureInfo.InvariantCulture), utc);
    }

    [Fact]
    public async Task CancellationIsPropagatedBeforeNetworkCall()
    {
        var calls = 0;
        var gateway = CreateGateway(_ =>
        {
            calls++;
            return Json(HttpStatusCode.OK, "{}");
        });
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gateway.GetUserProfileAsync(source.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ReadOnlyContractContainsNoOrderMutation()
    {
        var methods = typeof(IGrowwReadOnlyGateway).GetMethods();

        Assert.DoesNotContain(methods, method =>
            method.Name.Contains("Order", StringComparison.OrdinalIgnoreCase) ||
            method.Name.Contains("Trade", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PositionsUseOfficialReadOnlyEndpointAndMapFnoFields()
    {
        HttpRequestMessage? captured = null;
        var gateway = CreateGateway(request =>
        {
            captured = request;
            return Json(HttpStatusCode.OK, """
                {"status":"SUCCESS","payload":{"positions":[{"trading_symbol":"NIFTY26AUG24300PE","credit_quantity":325,"credit_price":113.8,"debit_quantity":0,"debit_price":0,"exchange":"NSE","quantity":325,"product":"NRML","net_price":113.8,"net_carry_forward_quantity":0,"net_carry_forward_price":0,"realised_pnl":0}]}}
                """);
        });

        var position = Assert.Single(await gateway.GetPositionsAsync("FNO", CancellationToken.None));

        Assert.Equal("NIFTY26AUG24300PE", position.TradingSymbol);
        Assert.Equal(325, position.Quantity);
        Assert.Equal("/v1/positions/user", captured!.RequestUri!.AbsolutePath);
        Assert.Contains("segment=FNO", captured.RequestUri.Query, StringComparison.Ordinal);
    }

    private static GrowwReadOnlyGateway CreateGateway(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.groww.in/") };
        return new GrowwReadOnlyGateway(
            new StubHttpClientFactory(client),
            new StubTokenProvider(),
            Options.Create(new GrowwOptions()));
    }


    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static GrowwInstrumentRecord Instrument(
        string exchangeToken,
        string tradingSymbol,
        string? isin,
        string instrumentType = "EQ") =>
        new("NSE", exchangeToken, tradingSymbol, $"NSE-{tradingSymbol}", instrumentType,
            "CASH", isin, null, null, null, 1, 0.05m, true, true);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubTokenProvider : IGrowwAccessTokenProvider
    {
        public ValueTask<string> GetAccessTokenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult("test-token");
        }
    }
}
