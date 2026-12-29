using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.Infrastructure.Execution;

internal static class LiveEntryQuoteVerifier
{
    internal sealed record Result(bool Allowed, string Reason, string? Source = null, DateTimeOffset? ObservedAtUtc = null, GrowwQuote? Quote = null);

    internal static Result Evaluate(GrowwQuote quote, DateTimeOffset now)
    {
        var at = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds) ?? quote.ObservedAtUtc;
        if (quote.Source is not ("Groww" or "Upstox") || at is null || at > now ||
            now - at > TimeSpan.FromSeconds(30) || quote.LastPrice <= 0 ||
            quote.BidPrice is not > 0 || quote.OfferPrice is null || quote.OfferPrice < quote.BidPrice ||
            quote.BidQuantity is not > 0 || quote.OfferQuantity is not > 0)
            return new(false, "No fresh executable option price/depth from Groww or Upstox.");
        return new(true, "Fresh option price/depth verified.", quote.Source, at, quote);
    }

    internal static Result EvaluateEntry(GrowwQuote quote, DateTimeOffset now, TimeSpan? maximumAge, decimal stop)
    {
        var result = Evaluate(quote, now);
        if (!result.Allowed || maximumAge is null) return result;
        if (now - result.ObservedAtUtc > maximumAge ||
            quote.LastTradeTimeEpochMilliseconds.HasValue && GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds) is null)
            return new(false, "Option quote expired before live entry submission.");
        if (quote.BidPrice <= stop || quote.LastPrice <= stop)
            return new(false, "Option bid or last price already reached the paper stop.");
        return result;
    }

    internal static async Task<Result> CheckAsync(IGrowwReadOnlyGateway marketData, GrowwQuoteRequest request,
        TimeProvider clock, TimeSpan? maximumAge, decimal stop, CancellationToken token, ProtectionQuoteCache? cache = null)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            Task<GrowwQuote> Read(GrowwQuoteRequest contract, CancellationToken ct) =>
                marketData is PaperMarketDataGateway routed && maximumAge.HasValue
                    ? routed.ReadQuoteAsync(contract, maximumAge, ct)
                    : marketData.GetQuoteAsync(contract, ct);
            var quote = maximumAge.HasValue && cache is not null
                ? (await EntryQuoteAcquisition.ReadLiveAsync(Read, cache, request, clock, timeout.Token)).Quote
                : await Read(request, timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return EvaluateEntry(quote, clock.GetUtcNow(), maximumAge, stop);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is GrowwApiException or HttpRequestException or TimeoutException or OperationCanceledException or InvalidOperationException or InvalidDataException)
        { return new(false, "Option data verification failed on available feeds; no order submitted."); }
    }
}
