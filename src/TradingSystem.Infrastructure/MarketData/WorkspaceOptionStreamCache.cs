using System.Collections.Frozen;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// Display-only last-trade stream. Never provides books or prices to execution,
// capture or stop management. Per-market snapshots ensure a closed position is
// removed without one market clearing another market's subscriptions.
internal sealed class WorkspaceOptionStreamCache
{
    private readonly object sync = new();
    private readonly Dictionary<string, DateTimeOffset> activeReadAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, GrowwQuoteRequest>> markets = new(StringComparer.Ordinal);
    private readonly Dictionary<GrowwQuoteRequest, WorkspaceOptionMark> quotes = new();
    private FrozenDictionary<string, GrowwQuoteRequest> active = FrozenDictionary<string, GrowwQuoteRequest>.Empty;
    private Dictionary<GrowwQuoteRequest, string> identities = new();

    internal void SetActive(string market, IEnumerable<(string Key, GrowwQuoteRequest Request)> items, DateTimeOffset? readAt = null)
    {
        if (market is not ("nifty" or "sensex")) throw new ArgumentOutOfRangeException(nameof(market));
        var next = items.Where(x => x.Key.StartsWith(x.Request.Exchange + "_FO|", StringComparison.Ordinal) &&
            x.Key.Length <= 128 && x.Request.Segment == "FNO").Distinct().ToArray();
        if (next.Length > 100 || next.GroupBy(x => x.Key, StringComparer.Ordinal).Any(g => g.Select(x => x.Request).Distinct().Count() != 1))
            throw new InvalidDataException("Ambiguous or oversized display option subscriptions.");
        lock (sync)
        {
            if (readAt.HasValue)
            {
                if (readAt.Value < activeReadAt.GetValueOrDefault(market)) return;
                activeReadAt[market] = readAt.Value;
            }
            if (markets.TryGetValue(market, out var prior) && prior.Count == next.Length &&
                next.All(x => prior.TryGetValue(x.Key, out var item) && x.Request == item)) return;
            markets[market] = next.ToDictionary(x => x.Key, x => x.Request, StringComparer.Ordinal);
            // Both directions must be unambiguous. Never carry a mark across a token remap.
            var pairs = markets.Values.SelectMany(x => x).Distinct().ToArray();
            var uniqueTokens = pairs.GroupBy(x => x.Key, StringComparer.Ordinal)
                .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            var byRequest = pairs.GroupBy(x => x.Value)
                .Where(g => g.Count() == 1 && uniqueTokens.Contains(g.Single().Key))
                .ToDictionary(g => g.Key, g => g.Single().Key);
            foreach (var request in quotes.Keys.ToArray())
                if (!byRequest.TryGetValue(request, out var key) || identities[request] != key)
                    quotes.Remove(request);
            identities = byRequest;
            Volatile.Write(ref active, byRequest.ToFrozenDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal));
        }
    }

    internal IReadOnlyDictionary<string, GrowwQuoteRequest> Active() => Volatile.Read(ref active);

    internal void Observe(GrowwQuoteRequest request, decimal price, DateTimeOffset source, DateTimeOffset received,
        string? token = null)
    {
        if (price <= 0m || source > received || received - source > TimeSpan.FromSeconds(4)) return;
        lock (sync)
        {
            if (!identities.TryGetValue(request, out var key) || token != null && key != token) return;
            if (!quotes.TryGetValue(request, out var old) || source > old.Source ||
                source == old.Source && received > old.Received)
                quotes[request] = new(price, source, received);
        }
    }

    internal WorkspaceOptionMark? Read(GrowwQuoteRequest request, DateTimeOffset now, DateTimeOffset notBefore)
    {
        var value = ForDisplay(request, now, notBefore);
        return value is not null && now - value.Source <= TimeSpan.FromSeconds(4) &&
            now - value.Received <= TimeSpan.FromSeconds(4) ? value : null;
    }

    internal WorkspaceOptionMark? ForDisplay(GrowwQuoteRequest request, DateTimeOffset now, DateTimeOffset notBefore)
    {
        lock (sync)
            return quotes.TryGetValue(request, out var value) && value.Source >= notBefore &&
                value.Received >= notBefore && value.Source <= value.Received && value.Received <= now ? value : null;
    }
}

internal sealed record WorkspaceOptionMark(decimal Price, DateTimeOffset Source, DateTimeOffset Received);
