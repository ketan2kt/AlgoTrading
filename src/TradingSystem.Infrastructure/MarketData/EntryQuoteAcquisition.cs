using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// Entry reads reuse the independently received exact-contract book. They never
// subscribe, re-date a receipt, change the preferred candle provider or bypass
// admission. The caller still checks source identity, expiry, liquidity and risk.
internal static class EntryQuoteAcquisition
{
    internal sealed record Receipt(GrowwQuote Quote, DateTimeOffset ReceivedAtUtc, bool CacheHit);

    // A live recheck needs a new book, never the cached snapshot that admitted
    // the paper trade. Require BOTH exchange time and receipt after this fence.
    internal static Task<Receipt> ReadLiveAsync(
        Func<GrowwQuoteRequest, CancellationToken, Task<GrowwQuote>> fetch,
        ProtectionQuoteCache cache, GrowwQuoteRequest request, TimeProvider clock, CancellationToken token) =>
        ReadCoreAsync(fetch, cache, request, clock, TimeSpan.FromSeconds(12), null, null,
            clock.GetUtcNow().AddTicks(1), token);

    // Match the held-book worker's two 2s attempts. The independent stop
    // observer stays active; never use a stale receipt to meet this budget.
    internal static async Task<GrowwQuote> ReadHeldAsync(
        Func<GrowwQuoteRequest, CancellationToken, Task<GrowwQuote>> fetch,
        ProtectionQuoteCache? cache, GrowwQuoteRequest request, TimeProvider clock,
        DateTimeOffset openedAt, CancellationToken token)
    {
        var receipt = await ReadCoreAsync(fetch, cache, request, clock, TimeSpan.FromSeconds(4),
            null, null, openedAt, token);
        return receipt.Quote;
    }

    internal static Task<Receipt> ReadAsync(
        Func<GrowwQuoteRequest, CancellationToken, Task<GrowwQuote>> fetch,
        ProtectionQuoteCache? cache, GrowwQuoteRequest request, TimeProvider clock,
        TimeSpan maximumWait, DateTimeOffset? expiresAt, CancellationToken token, string? requiredSource = null) =>
        ReadCoreAsync(fetch, cache, request, clock, maximumWait, expiresAt, requiredSource, null, token);

    private static async Task<Receipt> ReadCoreAsync(
        Func<GrowwQuoteRequest, CancellationToken, Task<GrowwQuote>> fetch,
        ProtectionQuoteCache? cache, GrowwQuoteRequest request, TimeProvider clock,
        TimeSpan maximumWait, DateTimeOffset? expiresAt, string? requiredSource,
        DateTimeOffset? openedAt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (expiresAt is { } deadline && deadline - now < maximumWait)
            maximumWait = deadline - now;
        if (maximumWait <= TimeSpan.Zero)
            throw new TimeoutException("The original entry opportunity expired before quote acquisition.");
        var requestDeadline = now + maximumWait;
        if (cache is not null && cache.TryGetObservation(request, now, out var saved, openedAt, requiredSource))
            return new(saved.Quote, saved.ReceivedAtUtc, true);

        using var budget = new CancellationTokenSource(maximumWait, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        Task<GrowwQuote>? pending = null;
        var available = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Notify(GrowwQuoteRequest changed, string source)
        {
            if (changed == request && (requiredSource is null || source == requiredSource))
                Volatile.Read(ref available).TrySetResult();
        }
        var watch = requiredSource is not null || openedAt is not null;
        if (cache is not null && watch) cache.BookUpdated += Notify;
        try
        {
            if (cache is not null && watch)
            {
                // Subscribe before the second lookup so a tick between the
                // initial miss and registration cannot be lost.
                while (true)
                {
                    var at = clock.GetUtcNow();
                    linked.Token.ThrowIfCancellationRequested();
                    if (at >= requestDeadline) throw new TimeoutException("Quote window closed.");
                    if (cache.TryGetObservation(request, at, out var fresh, openedAt, requiredSource))
                        return new(fresh.Quote, fresh.ReceivedAtUtc, true);
                    pending ??= fetch(request, linked.Token);
                    if (pending.IsCompleted) break;
                    await Task.WhenAny(pending, available.Task).WaitAsync(linked.Token);
                    if (pending.IsCompleted) break;
                    Volatile.Write(ref available, new(TaskCreationOptions.RunContinuationsAsynchronously));
                }
            }
            // A failing REST task and the other feed can complete together.
            // Check the book once more without reviving a cancelled read.
            if (watch && pending is { IsCompletedSuccessfully: false } &&
                cache is not null && !linked.IsCancellationRequested &&
                clock.GetUtcNow() is var checkedAt && checkedAt < requestDeadline &&
                cache.TryGetObservation(request, checkedAt, out var alternative, openedAt, requiredSource))
                return new(alternative.Quote, alternative.ReceivedAtUtc, true);
            pending ??= fetch(request, linked.Token);
            var quote = await pending.WaitAsync(linked.Token);
            // A provider which finishes after cancellation cannot revive an
            // expired request merely by returning a successful payload.
            if (budget.IsCancellationRequested || clock.GetUtcNow() > requestDeadline)
                throw new TimeoutException("Quote acquisition exceeded its freshness budget.");
            token.ThrowIfCancellationRequested();
            return new(quote, clock.GetUtcNow(), false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("Quote acquisition exceeded its freshness budget.");
        }
        finally
        {
            if (cache is not null && watch) cache.BookUpdated -= Notify;
            if (pending is not null && !pending.IsCompletedSuccessfully)
            {
                _ = pending.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                linked.Cancel();
            }
        }
    }
}
