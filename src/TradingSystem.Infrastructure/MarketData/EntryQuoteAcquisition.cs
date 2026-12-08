using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// Entry reads reuse the independently received exact-contract book. They never
// subscribe, re-date a receipt, change the preferred candle provider or bypass
// admission. The caller still checks source identity, expiry, liquidity and risk.
internal static class EntryQuoteAcquisition
{
    internal sealed record Receipt(GrowwQuote Quote, DateTimeOffset ReceivedAtUtc, bool CacheHit);

    internal static async Task<Receipt> ReadAsync(
        Func<GrowwQuoteRequest, CancellationToken, Task<GrowwQuote>> fetch,
        ProtectionQuoteCache? cache, GrowwQuoteRequest request, TimeProvider clock,
        TimeSpan maximumWait, DateTimeOffset? expiresAt, CancellationToken token, string? requiredSource = null)
    {
        token.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (expiresAt is { } deadline && deadline - now < maximumWait)
            maximumWait = deadline - now;
        if (maximumWait <= TimeSpan.Zero)
            throw new TimeoutException("The original entry opportunity expired before quote acquisition.");
        var requestDeadline = now + maximumWait;
        if (cache is not null && cache.TryGetObservation(request, now, out var saved, requiredSource: requiredSource))
            return new(saved.Quote, saved.ReceivedAtUtc, true);

        using var budget = new CancellationTokenSource(maximumWait, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        try
        {
            var quote = await fetch(request, linked.Token);
            // A provider which finishes after cancellation cannot revive an
            // expired request merely by returning a successful payload.
            if (budget.IsCancellationRequested || clock.GetUtcNow() > requestDeadline)
                throw new TimeoutException("Entry quote acquisition exceeded its existing freshness budget.");
            token.ThrowIfCancellationRequested();
            return new(quote, clock.GetUtcNow(), false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("Entry quote acquisition exceeded its existing freshness budget.");
        }
    }
}
