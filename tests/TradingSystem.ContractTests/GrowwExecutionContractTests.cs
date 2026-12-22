using System.Net;
using System.Text;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;

namespace TradingSystem.ContractTests;

public sealed class GrowwExecutionContractTests
{
    [Fact]
    public async Task AccountSnapshotPagesAllOrdersAndKeepsProductExchangeAndSignedExposure()
    {
        var paths = new List<string>();
        var gateway = CreateGateway(request =>
        {
            paths.Add(request.RequestUri!.PathAndQuery);
            var orders = Enumerable.Range(0, request.RequestUri.Query.Contains("page=0&") ? 100 : 1)
                .Select(n => new { groww_order_id = request.RequestUri.Query + n, order_reference_id = "",
                    trading_symbol = "OPT", exchange = "BSE", product = "NRML", transaction_type = "SELL",
                    quantity = 100, filled_quantity = 40, order_status = "CANCELLED", created_at = "2026-11-23T10:00:00",
                    trigger_price = (decimal?)null });
            return Task.FromResult(Json(HttpStatusCode.OK, request.RequestUri.AbsolutePath.Contains("positions")
                ? """{"status":"SUCCESS","payload":{"positions":[{"trading_symbol":"OPT","exchange":"BSE","product":"NRML","quantity":-40}]}}"""
                : System.Text.Json.JsonSerializer.Serialize(new { status = "SUCCESS", payload = new { order_list = orders } })));
        });
        var result = await gateway.ReadAccountAsync(CancellationToken.None);
        Assert.Equal(101, result.Orders.Count); Assert.Equal(3, paths.Count);
        Assert.Equal(-40, Assert.Single(result.Positions).Quantity);
        Assert.All(result.Orders, o => { Assert.Equal("BSE", o.Exchange); Assert.Equal("NRML", o.Product);
            Assert.Equal(new DateTimeOffset(2026,11,23,4,30,0,TimeSpan.Zero), o.CreatedAt); });
    }

    [Fact]
    public async Task ExternalFillReaderPaginatesAndWeightsActualExecutions()
    {
        var calls = 0;
        var gateway = CreateGateway(request =>
        {
            calls++;
            var rows = Enumerable.Range(0, calls == 1 ? 50 : 1).Select(n => new {
                groww_order_id = "manual", groww_trade_id = "t" + calls + "-" + n,
                transaction_type = "SELL", quantity = 2, price = calls == 1 ? 100m : 151m });
            return Task.FromResult(Json(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(
                new { status = "SUCCESS", payload = new { trade_list = rows } })));
        });
        var fill = await gateway.ReadExternalFillAsync("manual", 102, CancellationToken.None);
        Assert.Equal(2, calls); Assert.Equal(101m, fill.AveragePrice); Assert.Equal(102, fill.Quantity);
    }

    [Fact]
    public async Task MissingAccountArrayIsNotAFlatPositionAndMismatchedFillIsNotPnl()
    {
        var gateway = CreateGateway(_ => Task.FromResult(Json(HttpStatusCode.OK, """{"status":"SUCCESS","payload":{}}""")));
        await Assert.ThrowsAsync<InvalidDataException>(() => gateway.ReadAccountAsync(CancellationToken.None));
        gateway = CreateGateway(_ => Task.FromResult(Json(HttpStatusCode.OK,
            """{"status":"SUCCESS","payload":{"trade_list":[{"groww_order_id":"other","groww_trade_id":"t","transaction_type":"SELL","quantity":10,"price":100}]}}""")));
        await Assert.ThrowsAsync<InvalidDataException>(() => gateway.ReadExternalFillAsync("manual", 10, CancellationToken.None));
    }

    [Fact]
    public void OneRupeeExpansionLegHasAValidLowerBrokerLimit()
    {
        Assert.Equal(.95m, GrowwBrokerGateway.ProtectiveLimit(1m));
    }

    [Theory]
    [InlineData(true, 401)]
    [InlineData(false, 401)]
    [InlineData(false, 403)]
    public async Task AuthorizationFailureIdentifiesStageWithoutRetryOrSecrets(bool failLookup, int status)
    {
        var calls = new List<HttpMethod>();
        var gateway = CreateGateway(request =>
        {
            calls.Add(request.Method);
            return Task.FromResult(request.Method == HttpMethod.Get && !failLookup
                ? Json(HttpStatusCode.NotFound, "{}")
                : Json((HttpStatusCode)status, "sensitive-broker-body"));
        });

        var error = await Assert.ThrowsAsync<GrowwApiException>(() => gateway.SubmitAsync(
            new BrokerOrderRequest("LIVE-0001", Guid.NewGuid(), Direction.Buy, 65, 100m,
                TradingSymbol: "NIFTY26SEP24500CE", Exchange: "NSE"), CancellationToken.None));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(failLookup ? 1 : 2, calls.Count);
        Assert.Contains(failLookup ? "GET /v1/order/status/reference/{reference}" : "POST /v1/order/create", error.Message);
        Assert.Contains("route: direct", error.Message);
        Assert.Contains("allowlisted outbound IP", error.Message);
        Assert.DoesNotContain("LIVE-0001", error.Message);
        Assert.DoesNotContain("test-token", error.Message);
        Assert.DoesNotContain("sensitive-broker-body", error.Message);
    }

    [Fact]
    public async Task AdmissionCanBeWithdrawnAfterGrowwLookupWithNoOrderPost()
    {
        var lookups = 0;
        var gateway = CreateGateway(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            lookups++;
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.SubmitEntryAsync(
            new("LIVE-0001", Guid.NewGuid(), Direction.Buy, 65, 100m,
                TradingSymbol: "NIFTY26SEP24500CE", Exchange: "NSE"),
            _ => throw new InvalidOperationException("withdrawn"), CancellationToken.None));
        Assert.Equal(1, lookups);
    }

    [Fact]
    public async Task SubmitChecksReferenceThenUsesOfficialCreateContract()
    {
        var requests = new List<(HttpMethod Method, Uri Uri, string? Body, string? Token)>();
        var gateway = CreateGateway(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            requests.Add((request.Method, request.RequestUri!, body,
                request.Headers.Authorization?.Parameter));
            return request.Method == HttpMethod.Get
                ? Json(HttpStatusCode.NotFound, "{}")
                : Json(HttpStatusCode.OK,
                    """{"status":"SUCCESS","payload":{"groww_order_id":"GROW-1","order_status":"OPEN","order_reference_id":"LIVE-0001"}}""");
        });

        var snapshot = await gateway.SubmitAsync(new BrokerOrderRequest(
            "LIVE-0001", Guid.NewGuid(), Direction.Buy, 65, 100m,
            TradingSymbol: "NIFTY26SEP24500CE", Exchange: "NSE"), CancellationToken.None);

        Assert.Equal(OrderState.BrokerAcknowledged, snapshot.State);
        Assert.Equal(2, requests.Count);
        Assert.Equal("/v1/order/status/reference/LIVE-0001", requests[0].Uri.AbsolutePath);
        Assert.Equal("/v1/order/create", requests[1].Uri.AbsolutePath);
        Assert.Equal("test-token", requests[1].Token);
        Assert.Contains("\"segment\":\"FNO\"", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("\"order_reference_id\":\"LIVE-0001\"", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("\"transaction_type\":\"BUY\"", requests[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AmbiguousCreateIsNotRetriedAndRequiresReconciliation()
    {
        var createCalls = 0;
        var lookupCalls = 0;
        var gateway = CreateGateway(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                createCalls++;
                throw new HttpRequestException("connection lost after send");
            }
            lookupCalls++;
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        });

        await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(() => gateway.SubmitAsync(
            new BrokerOrderRequest("LIVE-0002", Guid.NewGuid(), Direction.Buy, 65, 100m,
                TradingSymbol: "NIFTY26SEP24500CE", Exchange: "NSE"), CancellationToken.None));

        Assert.Equal(1, createCalls);
        Assert.Equal(2, lookupCalls);
    }

    [Fact]
    public async Task EmptyTradeHistoryDoesNotMakeAnAcceptedOrderDisappear()
    {
        var gateway = CreateGateway(_ => Task.FromResult(Json(HttpStatusCode.NotFound, "{}")));

        Assert.Null(await gateway.GetAverageFillPriceAsync("GROW-1", CancellationToken.None));
    }

    [Fact]
    public async Task ReadOnlyOrderEvidenceIncludesStopTermsAndExchangeFills()
    {
        var paths = new List<string>();
        var gateway = CreateGateway(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            var payload = path switch
            {
                "/v1/order/status/reference/STOP-00001" =>
                    """{"status":"SUCCESS","payload":{"groww_order_id":"STOP-123","order_status":"COMPLETED","filled_quantity":65}}""",
                "/v1/order/detail/STOP-123" =>
                    """{"status":"SUCCESS","payload":{"order_status":"COMPLETED","order_type":"SL","price":145.90,"trigger_price":148.90,"average_fill_price":148.90,"created_at":"2026-10-30T11:07:10","exchange_time":"2026-10-30T11:07:11"}}""",
                "/v1/order/trades/STOP-123" =>
                    """{"status":"SUCCESS","payload":{"trade_list":[{"price":148.85,"quantity":20,"trade_date_time":"2026-10-30T05:38:29Z"},{"price":148.90,"quantity":45,"trade_date_time":"2026-10-30T05:38:30Z"}]}}""",
                _ => throw new InvalidOperationException(path)
            };
            return Task.FromResult(Json(HttpStatusCode.OK, payload));
        });

        var evidence = await gateway.GetOrderEvidenceAsync("Protection", "STOP-00001",
            CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal("SL", evidence.OrderType);
        Assert.Equal(148.90m, evidence.TriggerPrice);
        Assert.Equal(145.90m, evidence.LimitPrice);
        Assert.Equal(65, evidence.FilledQuantity);
        Assert.Equal(2, evidence.Fills.Count);
        Assert.Equal("2026-10-30T05:38:29Z", evidence.Fills[0].TradeDateTime);
        Assert.Equal((20 * 148.85m + 45 * 148.90m) / 65m, evidence.AverageFillPrice);
        Assert.Equal(3, paths.Count);
    }

    [Fact]
    public async Task InvalidLiveOrderIsRejectedBeforeNetworkAccess()
    {
        var calls = 0;
        var gateway = CreateGateway(_ =>
        {
            calls++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
        });

        await Assert.ThrowsAsync<ArgumentException>(() => gateway.SubmitAsync(
            new BrokerOrderRequest("short", Guid.NewGuid(), Direction.Buy, 65, 100m,
                TradingSymbol: "NIFTY26SEP24500CE", Exchange: "NSE"), CancellationToken.None));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ProtectionUsesDayStopLimitWithoutAnIndependentProfitTarget()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var gateway = CreateGateway(async request =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsolutePath,
                request.Content is null ? null : await request.Content.ReadAsStringAsync()));
            if (request.RequestUri!.AbsolutePath == "/v1/order/detail/STOP-123")
                return Json(HttpStatusCode.OK, """{"status":"SUCCESS","payload":{"groww_order_id":"STOP-123","order_status":"TRIGGER_PENDING","transaction_type":"SELL","order_type":"SL","quantity":65,"filled_quantity":0,"price":93.10,"trigger_price":95}}""");
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.NotFound, "{}");
            return Json(HttpStatusCode.Created,
                """{"status":"SUCCESS","payload":{"groww_order_id":"STOP-123","order_status":"OPEN"}}""");
        });

        var result = await gateway.CreateProtectionAsync(new BrokerProtectionRequest(
            "STOP-00001", Guid.NewGuid(), "NIFTY26SEP24500CE", "NSE", 65, 95m),
            CancellationToken.None);

        Assert.Equal("STOP-123", result.BrokerProtectionId);
        Assert.Equal(3, requests.Count);
        Assert.Equal("/v1/order/create", requests[1].Path);
        Assert.Contains("\"transaction_type\":\"SELL\"", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("\"order_type\":\"SL\"", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("\"trigger_price\":95", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("\"price\":93.1", requests[1].Body, StringComparison.Ordinal);
        Assert.Contains("\"validity\":\"DAY\"", requests[1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("target", requests[1].Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StopModificationUsesOfficialFnoOrderContract()
    {
        string? body = null;
        var gateway = CreateGateway(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, """{"status":"SUCCESS","payload":{"groww_order_id":"STOP-123","order_status":"TRIGGER_PENDING","transaction_type":"SELL","order_type":"SL","quantity":40,"filled_quantity":0,"price":95.55,"trigger_price":97.5}}""");
            body = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK,
                """{"status":"SUCCESS","payload":{"groww_order_id":"STOP-123","order_status":"OPEN"}}""");
        });

        var result = await gateway.ModifyProtectionAsync("STOP-123", 40, 97.50m,
            CancellationToken.None);

        Assert.Equal(40, result.Quantity);
        Assert.Equal(97.50m, result.StopLoss);
        Assert.Contains("\"groww_order_id\":\"STOP-123\"", body, StringComparison.Ordinal);
        Assert.Contains("\"order_type\":\"SL\"", body, StringComparison.Ordinal);
        Assert.Contains("\"quantity\":40", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NIFTY", 65)]
    [InlineData("SENSEX", 20)]
    public async Task LostStopUpdateReplyReadsSameOrderWithoutAnotherWrite(string market, int quantity)
    {
        var writes = 0;
        var reads = 0;
        var gateway = CreateGateway(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                writes++;
                throw new HttpRequestException("Lost modification response.");
            }
            Assert.Equal("/v1/order/detail/" + market, request.RequestUri!.AbsolutePath);
            if (++reads == 1) return Task.FromResult(Json(HttpStatusCode.BadGateway, "{}"));
            return Task.FromResult(Json(HttpStatusCode.OK,
                $$$"""{"status":"SUCCESS","payload":{"groww_order_id":"{{{market}}}","order_status":"TRIGGER_PENDING","transaction_type":"SELL","order_type":"SL","quantity":{{{quantity}}},"filled_quantity":0,"price":95.55,"trigger_price":97.5}}"""));
        });
        var result = await gateway.ModifyProtectionAsync(market, quantity, 97.5m, CancellationToken.None);
        Assert.Equal(market, result.BrokerProtectionId);
        Assert.Equal(97.5m, result.StopLoss);
        Assert.Equal(quantity, result.Quantity);
        Assert.Equal(1, writes);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task RequestedModificationWithStaleDetailIsNotConfirmation()
    {
        var reads = 0;
        var writes = 0;
        var gateway = CreateGateway(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                writes++;
                return Task.FromResult(Json(HttpStatusCode.OK,
                    """{"status":"SUCCESS","payload":{"groww_order_id":"STOP-123","order_status":"MODIFICATION_REQUESTED"}}"""));
            }
            reads++;
            return Task.FromResult(Json(HttpStatusCode.OK,
                """{"status":"SUCCESS","payload":{"groww_order_id":"STOP-123","order_status":"TRIGGER_PENDING","order_type":"SL","transaction_type":"SELL","quantity":40,"filled_quantity":0,"price":93.1,"trigger_price":95}}"""));
        });
        await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(() =>
            gateway.ModifyProtectionAsync("STOP-123", 40, 97.5m, CancellationToken.None));
        Assert.Equal(1, writes);
        Assert.Equal(5, reads);
    }

    [Theory]
    [InlineData("REJECTED")]
    [InlineData("COMPLETED")]
    [InlineData("CANCELLED")]
    public async Task StopModificationDoesNotAcceptADeadBrokerOrder(string status)
    {
        var gateway = CreateGateway(_ => Task.FromResult(Json(HttpStatusCode.OK,
            $"{{\"status\":\"SUCCESS\",\"payload\":{{\"groww_order_id\":\"STOP-123\",\"order_status\":\"{status}\"}}}}")));

        await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(() =>
            gateway.ModifyProtectionAsync("STOP-123", 40, 97.50m, CancellationToken.None));
    }

    [Theory]
    [InlineData("OPEN")]
    [InlineData("REJECTED")]
    public async Task StopCancellationDoesNotClaimSuccessWhileBrokerStillHasAnOrder(string status)
    {
        var gateway = CreateGateway(_ => Task.FromResult(Json(HttpStatusCode.OK,
            $"{{\"status\":\"SUCCESS\",\"payload\":{{\"groww_order_id\":\"STOP-123\",\"order_status\":\"{status}\"}}}}")));

        await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(() =>
            gateway.CancelProtectionAsync("STOP-123", CancellationToken.None));
    }

    private static GrowwBrokerGateway CreateGateway(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
    {
        var client = new HttpClient(new StubHandler(responder))
            { BaseAddress = new Uri("https://api.groww.in/") };
        return new GrowwBrokerGateway(new StubFactory(client), new StubTokenProvider(), null!,
            TimeProvider.System);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return responder(request);
        }
    }

    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubTokenProvider : IGrowwAccessTokenProvider
    {
        public ValueTask<string> GetAccessTokenAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult("test-token");
    }
}
