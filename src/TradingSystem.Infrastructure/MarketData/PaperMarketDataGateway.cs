using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using Microsoft.Extensions.DependencyInjection;

namespace TradingSystem.Infrastructure.MarketData;

// Paper engines and pre-entry live quote verification use this data adapter.
// Recorder, account/profile queries and broker order execution remain separate.
internal sealed class PaperMarketDataGateway(IGrowwReadOnlyGateway primary,
    UpstoxPaperDataClient backup, PaperDataSource state, TimeProvider clock) : IGrowwReadOnlyGateway, IPaperMarketRoute
{
    public string Source => state.Source;
    public string GetSource(string market) => state.GetSource(market);
    public string GetSource(Guid instrumentId) => state.GetSource(instrumentId);
    internal Task<GrowwHistoricalCandles> ReadPremiumHistoryAsync(string source,
        GrowwHistoricalCandleRequest request, CancellationToken token) =>
        ReadNativeHistoryAsync(source, request, token);

    // Supplemental reads are pinned to the requested provider. A missing
    // premium or cash minute must not switch the chart or management feed.
    internal Task<GrowwHistoricalCandles> ReadNativeHistoryAsync(string source,
        GrowwHistoricalCandleRequest request, CancellationToken token, bool scheduledClose = false) =>
        source == "Upstox" ? backup.GetHistoryAsync(request, token, scheduledClose: scheduledClose)
            : primary.GetHistoricalCandlesAsync(request, token);

    // The normal history cache can still contain the preceding minute. Only
    // the bounded missing-close repair may explicitly bypass that cached miss.
    internal Task<GrowwHistoricalCandles> ReadMissingSensexCloseAsync(string source,
        GrowwHistoricalCandleRequest request, CancellationToken token) =>
        ReadFreshNativeHistoryAsync(source, request, token);

    internal Task<GrowwHistoricalCandles> ReadFreshNativeHistoryAsync(string source,
        GrowwHistoricalCandleRequest request, CancellationToken token) =>
        source == "Upstox" ? backup.GetHistoryAsync(request, token, refreshClose: true)
            : primary.GetHistoricalCandlesAsync(request, token);

    internal static IGrowwReadOnlyGateway Resolve(IServiceProvider services) =>
        (IGrowwReadOnlyGateway?)services.GetService<PaperMarketDataGateway>() ?? services.GetRequiredService<IGrowwReadOnlyGateway>();
    private async Task<T> ReadAsync<T>(string? market, Func<CancellationToken, Task<T>> groww, Func<Task<T>> upstox,
        CancellationToken token, bool persistFallback = true)
    {
        await state.EnsureMarketAsync(market, token);
        if (market is null) return await groww(token);
        if (state.GetSource(market) == "Groww")
        {
            try
            {
                using var primaryTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                primaryTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                return await groww(primaryTimeout.Token);
            }
            catch (Exception e) when (!token.IsCancellationRequested && backup.Enabled &&
                e is GrowwApiException or HttpRequestException or TimeoutException or OperationCanceledException or InvalidOperationException)
            {
                var value = await upstox();
                if (persistFallback) await state.UseBackupAsync(market, token);
                return value;
            }
        }
        try { return await upstox(); }
        catch (Exception e) when (!token.IsCancellationRequested && e is GrowwApiException or HttpRequestException or
            TimeoutException or OperationCanceledException or InvalidDataException)
        {
            // A missing backup contract must not suppress an available primary.
            // Full candle-stream failback is coordinated by the preparation worker.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var value = await groww(timeout.Token);
            if (persistFallback && state.IsReady(market, "Groww")) await state.UsePrimaryAsync(market, token);
            return value;
        }
    }

    public Task<GrowwQuote> GetQuoteAsync(GrowwQuoteRequest request, CancellationToken token) =>
        ReadQuoteAsync(request, null, token);

    internal Task<GrowwQuote> ReadQuoteAsync(GrowwQuoteRequest request, TimeSpan? entryMaximumAge, CancellationToken token) =>
        ReadBookAsync(request, entryMaximumAge, persistFallback: true, token);

    // A thin futures book is not an outage of the cash/options stream.
    // Keep both book checks and failover, but leave routing to the decision feed.
    internal Task<GrowwQuote> ReadSensexSupplementAsync(string symbol, CancellationToken token) =>
        ReadBookAsync(new("BSE", "FNO", symbol), null, persistFallback: false, token);

    private Task<GrowwQuote> ReadBookAsync(GrowwQuoteRequest request, TimeSpan? entryMaximumAge,
        bool persistFallback, CancellationToken token) =>
        ReadAsync(Market(request.TradingSymbol), async primaryToken =>
    {
        var quote = await primary.GetQuoteAsync(request, primaryToken);
        var at = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds) ?? quote.ObservedAtUtc;
        if (quote.LastPrice <= 0 || request.Segment == "FNO" &&
            (at is null || quote.BidPrice is not > 0 || quote.OfferPrice is null || quote.OfferPrice < quote.BidPrice ||
             quote.BidQuantity is not > 0 || quote.OfferQuantity is not > 0))
            throw new GrowwApiException("Primary derivative price/book is incomplete.", "INCOMPLETE_BOOK");
        if (at is { } timestamp && (timestamp > clock.GetUtcNow() || clock.GetUtcNow() - timestamp > (entryMaximumAge ?? TimeSpan.FromSeconds(30))))
            throw new GrowwApiException("Primary quote is stale.", "STALE_DATA");
        return quote;
    }, async () =>
    {
        var quote = await backup.GetQuoteAsync(request, token);
        if (entryMaximumAge is { } limit)
        {
            var at = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds) ?? quote.ObservedAtUtc;
            if (at is null || at > clock.GetUtcNow() || clock.GetUtcNow() - at > limit)
                throw new InvalidDataException("Backup entry quote is stale.");
        }
        return quote;
    }, token, persistFallback);
    public Task<GrowwHistoricalCandles> GetHistoricalCandlesAsync(GrowwHistoricalCandleRequest request, CancellationToken token) =>
        ReadHistoryAsync(request, scheduledClose: false, token);

    internal Task<GrowwHistoricalCandles> ReadHistoryAsync(GrowwHistoricalCandleRequest request,
        bool scheduledClose, CancellationToken token) =>
        ReadAsync(Market(request.GrowwSymbol), async primaryToken =>
            ValidateCurrentHistory(request, await primary.GetHistoricalCandlesAsync(request, primaryToken), clock.GetUtcNow()),
            async () => ValidateCurrentHistory(request,
                await backup.GetHistoryAsync(request, token, scheduledClose: scheduledClose), clock.GetUtcNow()), token);

    internal static GrowwHistoricalCandles ValidateCurrentHistory(GrowwHistoricalCandleRequest request,
        GrowwHistoricalCandles history, DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(5.5));
        // Historical research and pre/post-session imports are not live-feed
        // checks. During capture, an HTTP 200 with old candles is still an
        // unavailable current stream and must exercise the existing fallback.
        if (Market(request.GrowwSymbol) is null || request.CandleInterval != "1minute" ||
            request.EndUtc < now.AddMinutes(-2) || request.StartUtc >= now ||
            local.TimeOfDay < new TimeSpan(9, 17, 0) || local.TimeOfDay > new TimeSpan(15, 30, 0) ||
            local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return history;
        if (history.IntervalInMinutes != 1 || !history.Candles.Any(bar =>
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(bar.SourceTimestamp).AddMinutes(1) is var closed &&
                closed <= request.EndUtc && closed <= now && now - closed <= TimeSpan.FromSeconds(90)))
            throw new GrowwApiException("Current native minute history is missing or stale.", "STALE_HISTORY");
        // A provider-confirmed zero-volume candle is valid history, not a
        // fabricated participation signal. The entry volume gate still applies.
        return history;
    }
    public Task<GrowwOptionChain> GetOptionChainAsync(GrowwOptionChainRequest request, CancellationToken token) =>
        ReadAsync(Market(request.Underlying), primaryToken => primary.GetOptionChainAsync(request, primaryToken), () => backup.GetChainAsync(request, token), token);
    // Cash history uses the exchange-qualified root with no expiry suffix.
    // It must use the same market route and freshness check as its future.
    internal static string? Market(string symbol) =>
        symbol == "BSE-SENSEX" || symbol.StartsWith("SENSEX", StringComparison.Ordinal) || symbol.StartsWith("BSE-SENSEX-", StringComparison.Ordinal) ? "SENSEX" :
        symbol == "NSE-NIFTY" || symbol.StartsWith("NIFTY", StringComparison.Ordinal) || symbol.StartsWith("NSE-NIFTY-", StringComparison.Ordinal) ? "NIFTY" : null;
    public Task<GrowwUserProfile> GetUserProfileAsync(CancellationToken token) => primary.GetUserProfileAsync(token);
    public Task<IReadOnlyList<GrowwPosition>> GetPositionsAsync(string segment, CancellationToken token) => primary.GetPositionsAsync(segment, token);
    public Task<IReadOnlyList<GrowwInstrumentRecord>> GetInstrumentMasterAsync(CancellationToken token) => primary.GetInstrumentMasterAsync(token);
    public Task<IReadOnlyList<DateOnly>> GetHistoricalExpiriesAsync(string exchange, string underlyingSymbol, int year, int? month, CancellationToken token) => primary.GetHistoricalExpiriesAsync(exchange, underlyingSymbol, year, month, token);
    public Task<IReadOnlyList<string>> GetHistoricalContractsAsync(string exchange, string underlyingSymbol, DateOnly expiryDate, CancellationToken token) => primary.GetHistoricalContractsAsync(exchange, underlyingSymbol, expiryDate, token);
}
