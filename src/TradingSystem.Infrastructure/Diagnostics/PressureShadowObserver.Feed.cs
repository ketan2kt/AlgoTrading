using System.Collections.Concurrent;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class PressureShadowObserver
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> lastTimely = new();
    private readonly Dictionary<string, DateTimeOffset> lastFeed = new();

    private async Task ObserveFeedAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            var next = NiftyClosedMinuteRefresh.CloseAt(now).AddSeconds(10);
            if (next <= now) next = next.AddMinutes(1);
            await Task.Delay(next - now, clock, token);
            foreach (var market in new[] { "nifty", "sensex" })
            {
                try { ObserveIfIdle(market); }
                catch (Exception ex) { LogUnavailable(logger, ex); }
            }
        }
    }

    // Read the same closed window as the entry worker, even during a position
    // or a late candle. No broker request, fabricated signal or entry approval.
    internal void ObserveIfIdle(string market)
    {
        var now = clock.GetUtcNow();
        var end = NiftyClosedMinuteRefresh.CloseAt(now);
        if (market is not ("nifty" or "sensex") || now - end > FuturesPressureEntryPolicy.Validity ||
            lastTimely.TryGetValue(market, out var scan) && scan >= end ||
            lastFeed.TryGetValue(market, out var seen) && seen >= end ||
            !cache.HasSessionActivity(end)) return;
        var (window, up, groww) = cache.Decision(market, end, out var options);
        var row = new PressureObservation(market, Guid.Empty, end, now, 0m, null, window,
            new("Unrated", "FeedOnly", null))
        {
            FeedOnly = true, UpstoxReady = up, GrowwReady = groww, SensexOptions = options,
            BookChecked = true, Book = cache.BookAtClose(market, end),
            UpstoxMinute = cache.Inspect(market, "Upstox", end),
            GrowwQuoteMinute = cache.ReceiptHealth(market,end),
            GrowwMinute = cache.Inspect(market, "Groww", end)
        };
        if (Enqueue(row)) lastFeed[market] = end;
    }
}
