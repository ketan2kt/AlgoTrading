using System.Collections.Concurrent;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.Infrastructure.Execution;

// A single closed minute of Nifty evidence. No reuse across providers, dates,
// expiries, contracts or lookbacks. Never change the broker or the chart feed.
internal sealed class NiftyOptionWindow(string source, DateTimeOffset end, int minutes, TimeProvider clock)
{
    private readonly ConcurrentDictionary<(Guid, string, bool), GrowwHistoricalCandles> ready = new();
    private readonly ConcurrentDictionary<(Guid, string, bool), byte> sparse = new();
    private int reads, hits, repairs;
    private volatile bool backoff;
    internal bool Incomplete { get; set; }
    internal bool CanRecover => (Incomplete || !sparse.IsEmpty) && !backoff;
    internal bool Throttled => backoff;
    internal object Metrics => new { source, end, minutes, reads, hits, repairs, backoff };
    internal int Hits => hits;
    internal static bool CanPreload(DateTimeOffset end, DateTimeOffset now) =>
        now >= end.AddSeconds(6) && now < end.AddSeconds(40);
    // Time spent doing independent chart checks counts towards the read,
    // never towards a second fresh timeout.
    internal sealed class Deadline : IDisposable
    {
        private readonly CancellationTokenSource timer;
        private readonly CancellationTokenSource linked;
        internal CancellationToken Token => linked.Token;
        internal Deadline(TimeProvider clock, DateTimeOffset close, CancellationToken stopping)
        {
            var remaining = close.AddMinutes(1) - clock.GetUtcNow();
            var limit = TimeSpan.FromMilliseconds(550);
            timer = new CancellationTokenSource(remaining <= TimeSpan.Zero ? TimeSpan.Zero :
                remaining < limit ? remaining : limit, clock);
            linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, timer.Token);
            if (remaining <= TimeSpan.Zero) linked.Cancel();
        }
        public void Dispose()
        {
            linked.Cancel();
            linked.Dispose();
            timer.Dispose();
        }
    }
    internal bool Matches(string feed, DateTimeOffset close, int length) =>
        feed == source && close == end && minutes == length;

    internal delegate Task<GrowwHistoricalCandles> ReadHistory(string provider,
        GrowwHistoricalCandleRequest request, CancellationToken token);

    internal Task<GrowwHistoricalCandles?> ReadAsync(IGrowwReadOnlyGateway gateway, Guid id, string symbol,
        bool interest, CancellationToken token)
    {
        if (gateway is PaperMarketDataGateway native)
            return ReadAsync(id, symbol, interest, native.ReadPremiumHistoryAsync, native.ReadFreshNativeHistoryAsync, token);
        Task<GrowwHistoricalCandles> Fetch(string _, GrowwHistoricalCandleRequest req, CancellationToken ct) =>
            gateway.GetHistoricalCandlesAsync(req, ct);
        return ReadAsync(id, symbol, interest, Fetch, Fetch, token);
    }

    internal async Task<GrowwHistoricalCandles?> ReadAsync(Guid id, string symbol, bool interest,
        ReadHistory fetch, ReadHistory refresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source is not ("Groww" or "Upstox") || string.IsNullOrWhiteSpace(symbol) ||
            id == Guid.Empty || end > clock.GetUtcNow() || minutes is not (6 or 13)) return null;
        var key = (id, symbol, interest);
        if (ready.TryGetValue(key, out var cached))
        {
            Interlocked.Increment(ref hits);
            // Only the late, idle preload may retry a usable but OI-poor leg.
            // Keep the original response available to a concurrent decision.
            var now = clock.GetUtcNow();
            if (!backoff && now >= end.AddSeconds(40) && now < end.AddSeconds(56) &&
                sparse.TryRemove(key, out _))
            {
                var late = new GrowwHistoricalCandleRequest("NSE", "FNO", symbol, end.AddMinutes(-minutes), end, "1minute");
                Interlocked.Increment(ref repairs);
                Interlocked.Increment(ref reads);
                try
                {
                    var fresh = await refresh(source, late, token).WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (clock.GetUtcNow() < end.AddMinutes(1) && Quality(fresh, interest, out var gap) > 0 && !gap)
                        return ready[key] = fresh;
                }
                catch (GrowwApiException ex) when (ex.StatusCode is 401 or 403 or 429 ||
                    ex.ErrorCode == "BACKUP_BACKOFF") { backoff = true; }
                catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403 or 429) { backoff = true; }
                catch (Exception ex) when (!token.IsCancellationRequested && Recoverable(ex)) { }
                token.ThrowIfCancellationRequested();
            }
            return cached;
        }

        var request = new GrowwHistoricalCandleRequest("NSE", "FNO", symbol, end.AddMinutes(-minutes), end, "1minute");
        GrowwHistoricalCandles? usable = null;
        var needsOi = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt != 0) Interlocked.Increment(ref repairs);
            Interlocked.Increment(ref reads);
            try
            {
                // Leave room for one recovery inside the original deadline,
                // even if the first transport ignores cancellation.
                var warming = minutes == 13 && clock.GetUtcNow() < end.AddMinutes(1);
                var firstLimit = TimeSpan.FromMilliseconds(warming ? 1500 : 320);
                using var timer = attempt == 0 ? new CancellationTokenSource(firstLimit, clock) : null;
                using var read = timer == null ? null : CancellationTokenSource.CreateLinkedTokenSource(timer.Token, token);
                var ct = read?.Token ?? token;
                var data = await (attempt == 0 ? fetch : refresh)(source, request, ct).WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                var quality = Quality(data, interest, out var gap);
                if (quality == 2)
                {
                    ready[key] = data;
                    return data;
                }
                // Retain the original policy's optional fields / Tilt fallback.
                // A failed retry cannot overwrite an otherwise usable response.
                if (quality == 1 && (usable == null || needsOi && !gap))
                {
                    usable = data;
                    needsOi = gap;
                }
            }
            catch (GrowwApiException ex) when (ex.StatusCode is 401 or 403 or 429 ||
                ex.ErrorCode == "BACKUP_BACKOFF") { backoff = true; break; }
            catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403 or 429) { backoff = true; break; }
            catch (Exception e) when (!token.IsCancellationRequested && Recoverable(e)) { }
        }
        token.ThrowIfCancellationRequested();
        // A valid close with unavailable optional fields still belongs to
        // the existing policy. Do not request the same sparse leg every tick.
        if (usable != null)
        {
            ready[key] = usable;
            if (needsOi && CanPreload(end, clock.GetUtcNow())) sparse.TryAdd(key, 0);
        }
        return usable;
    }

    internal static bool Recoverable(Exception e) => e is GrowwApiException or HttpRequestException or
        TimeoutException or OperationCanceledException or InvalidDataException or InvalidOperationException or
        System.Text.Json.JsonException or System.Data.Common.DbException or FormatException;

    private int Quality(GrowwHistoricalCandles data, bool interest, out bool missingInterest)
    {
        missingInterest = false;
        if (data.Source != source || data.IntervalInMinutes != 1) return 0;
        if (minutes == 6)
        {
            var mark = AutomatedPaperTradingService.Leg(data, source, end);
            // The momentum policy needs the latest close. Older comparison
            // marks are optional and the premium warning checks them itself.
            return mark is null ? 0 : 2;
        }

        var bars = new Dictionary<(int, bool, int), TradingSystem.Application.Execution.NiftyForecastLeg>();
        if (!AutomatedPaperTradingService.AddForecastBars(bars, data, source, end, 0, true)) return 0;
        bool HasOi(int ago) => bars.GetValueOrDefault((0, true, ago)) is { Volume: > 0, OpenInterest: > 0 };
        missingInterest = interest && (!HasOi(3) || !HasOi(9));
        if (bars.Count != minutes || missingInterest) return 1;
        return 2;
    }
}
