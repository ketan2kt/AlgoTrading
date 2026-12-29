using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Broker.Groww;

/// <summary>
/// Groww F&amp;O execution adapter. Submission is deliberately never retried. If the
/// create response is ambiguous, the client reference is queried before the
/// caller receives an unknown-outcome result.
/// </summary>
public sealed partial class GrowwBrokerGateway(
    IHttpClientFactory httpClientFactory,
    IGrowwAccessTokenProvider accessTokenProvider,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider) : ILiveExecutionBrokerGateway
{
    internal const string ApiClientName = "GrowwExecutionApi";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public TradingMode Mode => TradingMode.Live;
    public string Broker => "Groww";
    public string Account => "primary";
    public decimal ProtectionLimit(decimal stopLoss) => ProtectiveLimit(stopLoss);

    public Task<BrokerOrderSnapshot> SubmitAsync(BrokerOrderRequest request, CancellationToken cancellationToken) =>
        SubmitCoreAsync(request, null, cancellationToken);

    public Task<BrokerOrderSnapshot> SubmitEntryAsync(BrokerOrderRequest request,
        Func<CancellationToken, Task> beforeSend, CancellationToken cancellationToken) =>
        SubmitCoreAsync(request, beforeSend, cancellationToken);

    private async Task<BrokerOrderSnapshot> SubmitCoreAsync(BrokerOrderRequest request,
        Func<CancellationToken, Task>? beforeSend, CancellationToken cancellationToken)
    {
        ValidateLiveRequest(request);
        var existing = await GetOrderAsync(request.ClientReference, cancellationToken);
        if (existing is not null)
            return existing;

        var body = new
        {
            trading_symbol = request.TradingSymbol,
            quantity = request.Quantity,
            price = request.OrderType == "MARKET" ? 0m : request.ExecutionPrice,
            trigger_price = request.TriggerPrice ?? 0m,
            validity = "DAY",
            exchange = request.Exchange,
            segment = request.Segment,
            product = request.Product,
            order_type = request.OrderType,
            transaction_type = request.Direction == Direction.Buy ? "BUY" : "SELL",
            order_reference_id = request.ClientReference
        };

        try
        {
            var payload = await SendAsync<CreatePayload>(HttpMethod.Post, "/v1/order/create", body,
                cancellationToken, beforeSend);
            return new BrokerOrderSnapshot(request.ClientReference, Required(payload.GrowwOrderId),
                request.InstrumentId, request.Direction, request.Quantity, 0, null,
                MapState(payload.OrderStatus, 0, request.Quantity), timeProvider.GetUtcNow());
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            try
            {
                var recovered = await GetOrderAsync(request.ClientReference, cancellationToken);
                if (recovered is not null)
                    return recovered;
            }
            catch (Exception lookupException) when (lookupException is not OperationCanceledException)
            {
                throw new BrokerOrderOutcomeUnknownException(request.ClientReference,
                    new AggregateException(exception, lookupException));
            }

            throw new BrokerOrderOutcomeUnknownException(request.ClientReference, exception);
        }
    }

    public async Task<BrokerOrderSnapshot?> GetOrderAsync(string clientReference,
        CancellationToken cancellationToken)
    {
        ValidateReference(clientReference);
        try
        {
            var payload = await SendAsync<StatusPayload>(HttpMethod.Get,
                $"/v1/order/status/reference/{Uri.EscapeDataString(clientReference)}?segment=FNO", null,
                cancellationToken);
            var local = await ResolveOrderContextAsync(clientReference, cancellationToken);
            var priced = payload.FilledQuantity > 0 && local?.Direction == Direction.Buy
                ? await ExecutionFillPrice.ReadAsync(ct => ReadPricedFillsAsync(payload.GrowwOrderId, ct), cancellationToken)
                : await ReadPricedFillsAsync(payload.GrowwOrderId, cancellationToken);
            return new BrokerOrderSnapshot(clientReference, Required(payload.GrowwOrderId),
                local?.InstrumentId ?? Guid.Empty, local?.Direction ?? Direction.Buy,
                local?.RequestedQuantity ?? payload.FilledQuantity, payload.FilledQuantity,
                priced.Quantity == payload.FilledQuantity ? priced.Average : null, MapState(payload.OrderStatus, payload.FilledQuantity,
                    local?.RequestedQuantity ?? payload.FilledQuantity),
                timeProvider.GetUtcNow()) { PricedQuantity = priced.Quantity };
        }
        catch (GrowwApiException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<BrokerOrderSnapshot> CancelAsync(string clientReference,
        CancellationToken cancellationToken)
    {
        var order = await GetOrderAsync(clientReference, cancellationToken)
                    ?? throw new BrokerOrderNotFoundException(clientReference);
        var payload = await SendAsync<CreatePayload>(HttpMethod.Post, "/v1/order/cancel",
            new { segment = "FNO", groww_order_id = order.BrokerOrderId }, cancellationToken);
        return order with
        {
            State = MapState(payload.OrderStatus, order.FilledQuantity, order.RequestedQuantity),
            UpdatedAtUtc = timeProvider.GetUtcNow()
        };
    }

    public async Task<BrokerProtectionSnapshot> CreateProtectionAsync(
        BrokerProtectionRequest request, CancellationToken cancellationToken)
    {
        ValidateReference(request.ClientReference);
        if (request.InstrumentId == Guid.Empty || string.IsNullOrWhiteSpace(request.TradingSymbol) ||
            request.Exchange is not ("NSE" or "BSE") || request.Quantity <= 0 ||
            request.StopLoss <= .05m)
            throw new ArgumentException("Groww stop protection fields are invalid.", nameof(request));
        // A DAY stop-limit order is a broker-side safety net. Paper decisions remain
        // authoritative for profit targets, partial exits and final exits. An OCO
        // target would close runners independently of the paper strategy.
        var order = await SubmitAsync(new BrokerOrderRequest(request.ClientReference,
            request.InstrumentId, Direction.Sell, request.Quantity,
            ProtectiveLimit(request.StopLoss), TradingSymbol: request.TradingSymbol,
            Exchange: request.Exchange, Segment: "FNO", Product: "NRML",
            OrderType: "SL", TriggerPrice: request.StopLoss), cancellationToken);
        if (order.State != OrderState.BrokerAcknowledged || order.FilledQuantity != 0)
            throw new BrokerOrderOutcomeUnknownException(request.ClientReference);
        var verified = await ConfirmProtectionAsync(order.BrokerOrderId, request.Quantity, request.StopLoss, cancellationToken);
        return verified with { ClientReference = request.ClientReference };
    }

    public async Task<BrokerProtectionSnapshot> ModifyProtectionAsync(string brokerProtectionId,
        int quantity, decimal stopLoss, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(brokerProtectionId) || quantity <= 0 || stopLoss <= .05m)
            throw new ArgumentException("Groww stop modification fields are invalid.");
        CreatePayload payload;
        try
        {
            payload = await SendAsync<CreatePayload>(HttpMethod.Post, "/v1/order/modify", new
            {
                groww_order_id = brokerProtectionId,
                segment = "FNO",
                quantity,
                order_type = "SL",
                trigger_price = stopLoss,
                price = ProtectiveLimit(stopLoss)
            }, cancellationToken);
        }
        catch (Exception ex) when (UncertainStopResponse(ex, cancellationToken))
        {
            // A lost reply is not a failed modification. Only read back the original order.
            return await ConfirmProtectionAsync(brokerProtectionId, quantity, stopLoss, cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(payload.OrderStatus) ||
            payload.OrderStatus.Equals("REJECTED", StringComparison.OrdinalIgnoreCase) ||
            payload.OrderStatus.Equals("FAILED", StringComparison.OrdinalIgnoreCase) ||
            payload.OrderStatus.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) ||
            payload.OrderStatus.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase) ||
            payload.OrderStatus.Equals("EXECUTED", StringComparison.OrdinalIgnoreCase))
            throw new BrokerOrderOutcomeUnknownException(brokerProtectionId);
        if (payload.GrowwOrderId is not null && payload.GrowwOrderId != brokerProtectionId)
            throw new BrokerOrderOutcomeUnknownException(brokerProtectionId);
        return await ConfirmProtectionAsync(brokerProtectionId, quantity, stopLoss, cancellationToken);
    }

    private static bool UncertainStopResponse(Exception ex, CancellationToken token) =>
        !token.IsCancellationRequested && ex is (HttpRequestException or OperationCanceledException or
            IOException or JsonException or GrowwApiException { StatusCode: 408 or >= 500 });

    public async Task<BrokerProtectionSnapshot> ConfirmProtectionAsync(string id, int quantity,
        decimal stopLoss, CancellationToken cancellationToken)
    {
        // Modify/create acknowledgement can mean MODIFICATION_REQUESTED; verify the actual
        // sell stop on the same broker ID. Poll reads only; never resend an uncertain mutation.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            OrderDetailPayload? detail = null;
            try
            {
                detail = await SendAsync<OrderDetailPayload>(HttpMethod.Get,
                    $"/v1/order/detail/{Uri.EscapeDataString(id)}?segment=FNO", null, cancellationToken);
            }
            catch (GrowwApiException ex) when (ex.StatusCode == 404) { }
            catch (Exception ex) when (UncertainStopResponse(ex, cancellationToken)) { }
            if (detail is not null && detail.OrderId == id && detail.OrderType == "SL" &&
                detail.TransactionType == "SELL" && detail.OrderStatus is ("TRIGGER_PENDING" or "OPEN") &&
                detail.Quantity == quantity && detail.FilledQuantity == 0 &&
                detail.TriggerPrice == stopLoss && detail.Price == ProtectiveLimit(stopLoss))
                return new(string.Empty, id, detail.OrderStatus, quantity, stopLoss, timeProvider.GetUtcNow());
            if (detail?.FilledQuantity > 0 || detail?.OrderStatus is "CANCELLED" or "REJECTED" or "FAILED" or "COMPLETED" or "EXECUTED")
                break;
            if (attempt < 4) await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
        throw new BrokerOrderOutcomeUnknownException(id);
    }

    public async Task CancelProtectionAsync(string brokerProtectionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(brokerProtectionId))
            throw new ArgumentException("Groww stop order identifier is required.", nameof(brokerProtectionId));
        var payload = await SendAsync<CreatePayload>(HttpMethod.Post, "/v1/order/cancel",
            new { segment = "FNO", groww_order_id = brokerProtectionId }, cancellationToken);
        if (payload.OrderStatus is not null &&
            !payload.OrderStatus.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))
            throw new BrokerOrderOutcomeUnknownException(brokerProtectionId);
    }

    public async Task<IReadOnlyList<BrokerPositionSnapshot>> GetPositionsAsync(
        CancellationToken cancellationToken)
    {
        var payload = await SendAsync<PositionsPayload>(HttpMethod.Get,
            "/v1/positions/user?segment=FNO", null, cancellationToken);
        var positions = payload.Positions ?? [];
        var symbols = positions.Where(p => p.Quantity != 0 && !string.IsNullOrWhiteSpace(p.TradingSymbol))
            .Select(p => p.TradingSymbol!).Distinct(StringComparer.Ordinal).ToArray();
        if (symbols.Length == 0) return [];
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        // Do not materialize the entire active derivatives catalogue at every
        // account check. Duplicate matches for an exposed symbol still fail closed.
        var instruments = await ActivePositionContracts(db, symbols)
            .Select(value => new { value.TradingSymbol, value.Id })
            .ToDictionaryAsync(value => value.TradingSymbol, value => value.Id, StringComparer.Ordinal, cancellationToken);
        var result = new List<BrokerPositionSnapshot>();
        foreach (var position in positions)
        {
            if (position.Quantity == 0 || string.IsNullOrWhiteSpace(position.TradingSymbol) ||
                !instruments.TryGetValue(position.TradingSymbol, out var instrumentId))
                continue;
            result.Add(new BrokerPositionSnapshot(instrumentId,
                position.Quantity > 0 ? Direction.Buy : Direction.Sell,
                Math.Abs(position.Quantity), position.NetPrice));
        }
        return result;
    }

    internal static IQueryable<Instrument> ActivePositionContracts(TradingDbContext db, string[] symbols) =>
        db.Instruments.AsNoTracking().Where(value => value.IsActive && symbols.Contains(value.TradingSymbol));

    public async Task<BrokerReconciliationResult> ReconcileAsync(
        IReadOnlyCollection<ExpectedBrokerPosition> expectedPositions,
        CancellationToken cancellationToken)
    {
        var actual = await GetPositionsAsync(cancellationToken);
        var expectedMap = expectedPositions.GroupBy(x => (x.InstrumentId, x.Direction))
            .ToDictionary(x => x.Key, x => x.Sum(v => v.Quantity));
        var actualMap = actual.GroupBy(x => (x.InstrumentId, x.Direction))
            .ToDictionary(x => x.Key, x => x.Sum(v => v.Quantity));
        var mismatches = new List<string>();
        foreach (var key in expectedMap.Keys.Union(actualMap.Keys))
        {
            expectedMap.TryGetValue(key, out var expected);
            actualMap.TryGetValue(key, out var observed);
            if (expected != observed)
                mismatches.Add($"{key.InstrumentId:N}/{key.Direction}: expected {expected}, actual {observed}.");
        }
        return new BrokerReconciliationResult(mismatches.Count == 0, mismatches.Count == 0,
            mismatches, timeProvider.GetUtcNow());
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, Func<CancellationToken, Task>? beforeSend = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await accessTokenProvider.GetAccessTokenAsync(cancellationToken));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("X-API-VERSION", "1.0");
        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);
        if (beforeSend is not null) await beforeSend(cancellationToken);
        using var response = await httpClientFactory.CreateClient(ApiClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Keep the numeric prefix used by execution failure classification. Never
            // include response bodies, bearer tokens, or client references in diagnostics.
            var operation = path.Split('?', 2)[0];
            if (operation.StartsWith("/v1/order/status/reference/", StringComparison.Ordinal))
                operation = "/v1/order/status/reference/{reference}";
            else if (operation.StartsWith("/v1/order/trades/", StringComparison.Ordinal))
                operation = "/v1/order/trades/{orderId}";
            else if (operation.StartsWith("/v1/order-advance/modify/", StringComparison.Ordinal))
                operation = "/v1/order-advance/modify/{orderId}";
            else if (operation.StartsWith("/v1/order-advance/cancel/", StringComparison.Ordinal))
                operation = "/v1/order-advance/cancel/{segment}/{type}/{orderId}";
            var route = request.RequestUri?.Host == "api.groww.in" ? "direct" : "relay";
            var guidance = (int)response.StatusCode is 401 or 403
                ? " Check token validity and Groww's allowlisted outbound IP; successful quotes do not verify order authorization."
                : string.Empty;
            throw new GrowwApiException(
                $"Groww execution API returned {(int)response.StatusCode}. Operation: {method} {operation}; route: {route}.{guidance}",
                statusCode: (int)response.StatusCode);
        }
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<T>>(JsonOptions, cancellationToken)
                       ?? throw new GrowwApiException("Groww execution API returned an empty response.");
        if (!string.Equals(envelope.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase) || envelope.Payload is null)
            throw new GrowwApiException("Groww execution API reported failure.");
        return envelope.Payload;
    }

    internal async Task<decimal?> GetAverageFillPriceAsync(string? orderId, CancellationToken cancellationToken) =>
        (await ReadPricedFillsAsync(orderId, cancellationToken)).Average;

    private async Task<(decimal? Average, int Quantity)> ReadPricedFillsAsync(string? orderId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(orderId)) return (null,0);
        try
        {
            var payload = await SendAsync<TradesPayload>(HttpMethod.Get,
                $"/v1/order/trades/{Uri.EscapeDataString(orderId)}?segment=FNO&page=0&page_size=50", null,
                cancellationToken);
            var trades = payload.TradeList ?? [];
            var quantity = trades.Sum(x => x.Quantity);
            return (quantity == 0 ? null : trades.Sum(x => x.Price * x.Quantity) / quantity,
                trades.All(x => x.Price > 0 && x.Quantity > 0) ? quantity : 0);
        }
        catch (GrowwApiException exception) when (exception.StatusCode == 404)
        {
            // An accepted but unfilled order can have no trade history yet. Do
            // not turn that into a missing order and accidentally submit twice.
            return (null,0);
        }
    }

    public async Task<LiveBrokerOrderEvidence?> GetOrderEvidenceAsync(string role,
        string clientReference, CancellationToken cancellationToken)
    {
        ValidateReference(clientReference);
        StatusPayload status;
        try
        {
            status = await SendAsync<StatusPayload>(HttpMethod.Get,
                $"/v1/order/status/reference/{Uri.EscapeDataString(clientReference)}?segment=FNO",
                null, cancellationToken);
        }
        catch (GrowwApiException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
        var orderId = Required(status.GrowwOrderId);
        OrderDetailPayload? detail = null;
        try
        {
            detail = await SendAsync<OrderDetailPayload>(HttpMethod.Get,
                $"/v1/order/detail/{Uri.EscapeDataString(orderId)}?segment=FNO",
                null, cancellationToken);
        }
        catch (GrowwApiException exception) when (exception.StatusCode == 404) { }
        TradesPayload? trades;
        try
        {
            trades = await SendAsync<TradesPayload>(HttpMethod.Get,
                $"/v1/order/trades/{Uri.EscapeDataString(orderId)}?segment=FNO&page=0&page_size=50",
                null, cancellationToken);
        }
        catch (GrowwApiException exception) when (exception.StatusCode == 404)
        {
            trades = null;
        }
        var fills = (trades?.TradeList ?? []).Where(value => value.Quantity > 0)
            .Select(value => new LiveBrokerFillEvidence(value.Quantity, value.Price,
                value.TradeDateTime)).ToArray();
        var totalQuantity = fills.Sum(value => value.Quantity);
        decimal? averageFill = totalQuantity > 0
            ? fills.Sum(value => value.Price * value.Quantity) / totalQuantity
            : detail?.AverageFillPrice;
        return new LiveBrokerOrderEvidence(role, clientReference, orderId,
            detail?.OrderStatus ?? status.OrderStatus, detail?.OrderType,
            detail?.Price, detail?.TriggerPrice, status.FilledQuantity, averageFill,
            detail?.CreatedAt, detail?.ExchangeTime, timeProvider.GetUtcNow(), fills);
    }

    private async Task<LocalOrderContext?> ResolveOrderContextAsync(string clientReference,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var recorded = await (from order in db.Orders.AsNoTracking()
                join risk in db.RiskDecisions.AsNoTracking() on order.RiskDecisionId equals risk.Id
                join signal in db.Signals.AsNoTracking() on risk.SignalId equals signal.Id
                where order.Mode == TradingMode.Live && order.ClientReference == clientReference
                select new LocalOrderContext(signal.InstrumentId, signal.Direction, order.RequestedQuantity))
            .SingleOrDefaultAsync(cancellationToken);
        if (recorded is not null) return recorded;
        var entry = await db.LiveExecutionIntents.AsNoTracking()
            .Where(value => value.ClientReference == clientReference)
            .Select(value => new LocalOrderContext(value.InstrumentId, value.Direction, value.Quantity))
            .SingleOrDefaultAsync(cancellationToken);
        if (entry is not null) return entry;
        // Swing day-renewal and gap-recovery references are persisted before transmission.
        return await db.LiveExecutionIntents.AsNoTracking().Where(value => value.IsSwing &&
                (value.RenewedProtectionReference == clientReference || value.SwingExitReference == clientReference))
            .Select(value => new LocalOrderContext(value.InstrumentId, Direction.Sell, value.FilledQuantity))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static void ValidateLiveRequest(BrokerOrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateReference(request.ClientReference);
        if (request.InstrumentId == Guid.Empty || request.Quantity <= 0 ||
            string.IsNullOrWhiteSpace(request.TradingSymbol) ||
            request.Exchange is not ("NSE" or "BSE") || request.Segment != "FNO" ||
            request.Product is not ("MIS" or "NRML") ||
            request.OrderType is not ("MARKET" or "LIMIT" or "SL" or "SL_M"))
            throw new ArgumentException("Live Groww F&O order fields are invalid.", nameof(request));
    }

    private static void ValidateReference(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 8 or > 20 ||
            value.Count(c => c == '-') > 2 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("Groww order reference must be 8-20 alphanumeric characters with at most two hyphens.");
    }

    private static string Required(string? value) => !string.IsNullOrWhiteSpace(value)
        ? value : throw new GrowwApiException("Groww response omitted the order id.");

    private static OrderState MapState(string? status, int filled, int requested) => status?.ToUpperInvariant() switch
    {
        "COMPLETED" or "EXECUTED" when requested > 0 && filled >= requested => OrderState.Filled,
        "COMPLETED" or "EXECUTED" => OrderState.PartiallyFilled,
        "OPEN" or "TRIGGER_PENDING" or "PENDING" or "NEW" or "PLACED" or "ACKED" or "APPROVED" =>
            filled > 0 ? OrderState.PartiallyFilled : OrderState.BrokerAcknowledged,
        "CANCELLATION_REQUESTED" => OrderState.CancelPending,
        "CANCELLED" => OrderState.Cancelled,
        "REJECTED" or "FAILED" => OrderState.RejectedByBroker,
        _ => OrderState.ReconciliationRequired
    };

    internal static decimal ProtectiveLimit(decimal stopLoss)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(stopLoss, .05m);
        var desired = stopLoss - Math.Max(.05m, stopLoss * .02m);
        return Math.Max(.05m, Math.Floor(desired / .05m) * .05m);
    }

    private static string FormatPrice(decimal value) =>
        value.ToString("0.00##", System.Globalization.CultureInfo.InvariantCulture);

    private sealed record Envelope<T>([property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("payload")] T? Payload);
    private sealed record CreatePayload([property: JsonPropertyName("groww_order_id")] string? GrowwOrderId,
        [property: JsonPropertyName("order_status")] string? OrderStatus);
    private sealed record StatusPayload([property: JsonPropertyName("groww_order_id")] string? GrowwOrderId,
        [property: JsonPropertyName("order_status")] string? OrderStatus,
        [property: JsonPropertyName("filled_quantity")] int FilledQuantity);
    private sealed record OrderDetailPayload(
        [property: JsonPropertyName("groww_order_id")] string? OrderId,
        [property: JsonPropertyName("transaction_type")] string? TransactionType,
        [property: JsonPropertyName("quantity")] int? Quantity,
        [property: JsonPropertyName("filled_quantity")] int? FilledQuantity,
        [property: JsonPropertyName("order_status")] string? OrderStatus,
        [property: JsonPropertyName("order_type")] string? OrderType,
        [property: JsonPropertyName("price")] decimal? Price,
        [property: JsonPropertyName("trigger_price")] decimal? TriggerPrice,
        [property: JsonPropertyName("average_fill_price")] decimal? AverageFillPrice,
        [property: JsonPropertyName("created_at")] string? CreatedAt,
        [property: JsonPropertyName("exchange_time")] string? ExchangeTime);
    private sealed record TradesPayload([property: JsonPropertyName("trade_list")] TradePayload[]? TradeList);
    private sealed record TradePayload([property: JsonPropertyName("price")] decimal Price,
        [property: JsonPropertyName("quantity")] int Quantity,
        [property: JsonPropertyName("trade_date_time")] string? TradeDateTime = null);
    private sealed record PositionsPayload([property: JsonPropertyName("positions")] PositionPayload[]? Positions);
    private sealed record PositionPayload([property: JsonPropertyName("trading_symbol")] string? TradingSymbol,
        [property: JsonPropertyName("quantity")] int Quantity,
        [property: JsonPropertyName("net_price")] decimal NetPrice);
    private sealed record LocalOrderContext(Guid InstrumentId, Direction Direction, int RequestedQuantity);
}
