using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using Evidence = TradingSystem.Infrastructure.MarketData.EntryPremiumResponse.Evidence;

namespace TradingSystem.Infrastructure.MarketData;

// One evaluation only. Nothing is shared across a feed change, retry or new minute.
internal sealed class NiftyEntryPremium(string source, DateTimeOffset end, TimeProvider clock,
    CancellationToken stopping) : IDisposable
{
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private readonly Dictionary<string, GrowwHistoricalCandles> pair = new(StringComparer.Ordinal);
    internal static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(200);
    private int readsStarted;
    internal int Reads => Volatile.Read(ref readsStarted);
    internal bool Reused { get; private set; }

    internal void Remember(string symbol, GrowwHistoricalCandles leg)
    {
        if (leg.Source == source && leg.IntervalInMinutes == 1) pair[symbol] = leg;
    }

    internal Task<Evidence> ReadAsync(PremiumResponseWindow? response, NiftyAfternoonWindow? warning,
        string? symbol, IGrowwReadOnlyGateway gateway, DateTimeOffset expires)
    {
        if (gateway is PaperMarketDataGateway paper)
            return ReadAsync(response, warning, symbol, expires,
                paper.ReadPremiumHistoryAsync, paper.ReadFreshNativeHistoryAsync, true);

        Task<GrowwHistoricalCandles> Fetch(string _, GrowwHistoricalCandleRequest request, CancellationToken token) =>
            gateway.GetHistoricalCandlesAsync(request, token);
        return ReadAsync(response, warning, symbol, expires, Fetch, Fetch, false);
    }

    internal delegate Task<GrowwHistoricalCandles> FetchHistory(
        string provider, GrowwHistoricalCandleRequest request, CancellationToken token);

    internal async Task<Evidence> ReadAsync(PremiumResponseWindow? response, NiftyAfternoonWindow? warning,
        string? symbol, DateTimeOffset expires, FetchHistory fetch, FetchHistory fresh, bool hasBackup)
    {
        stopping.ThrowIfCancellationRequested();
        if (response == null && warning == null) return new(null, null, null);
        var started = clock.GetTimestamp();
        var now = clock.GetUtcNow();
        var deadline = expires < now + Budget ? expires : now + Budget;
        if (string.IsNullOrWhiteSpace(symbol) || source is not ("Groww" or "Upstox") ||
            now < end || deadline <= now || response != null && (response.EndUtc != end ||
            response.Exchange != "NSE" || response.LookbackMinutes != 5) ||
            warning != null && warning.EndUtc != end)
            return new(response?.Missing("Invalid Nifty premium window", source), null, "Invalid Nifty premium window");

        using var reads = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        async Task<Evidence> Read(string provider, FetchHistory reader, PremiumResponseWindow? required, bool usePair = false)
        {
            var remaining = deadline - now - clock.GetElapsedTime(started);
            return await EntryPremiumResponse.ReadEvidenceAsync(required, warning, symbol, provider,
                (feed, request, token) =>
                {
                    if (usePair && pair.TryGetValue(symbol, out var leg))
                    {
                        Reused = true;
                        return Task.FromResult(leg);
                    }
                    Interlocked.Increment(ref readsStarted);
                    return reader(feed, request, token);
                }, clock, deadline, reads.Token, remaining);
        }

        static bool HasResponse(Evidence item) => item.Response is { Unavailable: null };
        bool Complete(Evidence item) => (warning == null || item.PremiumRise.HasValue) &&
            (response == null || HasResponse(item));

        async Task<Evidence> Selected()
        {
            var first = await Read(source, fetch, response, usePair: true);
            if (Complete(first) || first.Response?.Reject == true || clock.GetUtcNow() >= deadline ||
                first.Unavailable is not (null or "Incomplete premium evidence")) return first;
            // An early snapshot can omit the close. One native retry, bypassing
            // a cached miss. Preserve an already measured PE response.
            var retry = await Read(source, fresh, response);
            return HasResponse(first) ? retry with { Response = first.Response } : retry;
        }

        try
        {
            var selected = Selected();
            if (warning == null || !hasBackup) return await selected;
            // Hedge a slow read, not an already complete one. The second
            // provider may only supply an independent, full extension window;
            // never a quote, PE gain decision, or individual replacement bar.
            if (!selected.IsCompleted)
                await Task.WhenAny(selected, Task.Delay(TimeSpan.FromMilliseconds(45), clock, reads.Token));
            if (selected.IsCompleted)
            {
                var ready = await selected;
                if (ready.PremiumRise.HasValue || ready.Response?.Reject == true ||
                    clock.GetUtcNow() >= deadline) return ready;
            }

            var alternate = Read(source == "Groww" ? "Upstox" : "Groww", fresh, null);
            if (response == null && await Task.WhenAny(selected, alternate) == alternate &&
                (await alternate).PremiumRise.HasValue) return await alternate;
            var preferred = await selected;
            if (preferred.PremiumRise.HasValue || preferred.Response?.Reject == true) return preferred;
            var backup = await alternate;
            return backup.PremiumRise.HasValue ? backup with { Response = preferred.Response } : preferred;
        }
        finally
        {
            reads.Cancel();
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
