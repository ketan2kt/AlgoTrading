using System.Collections.Concurrent;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// Display-only last-trade stream. Never provides books or prices to execution,
// capture or stop management. Per-market snapshots ensure a closed position is
// removed without one market clearing another market's subscriptions.
internal sealed class WorkspaceOptionStreamCache
{
    private readonly object sync = new();
    private readonly Dictionary<string, Dictionary<string, GrowwQuoteRequest>> markets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<GrowwQuoteRequest, WorkspaceOptionMark> quotes = new();

    internal void SetActive(string market, IEnumerable<(string Key, GrowwQuoteRequest Request)> items)
    {
        if (market is not ("nifty" or "sensex" or "bank-nifty")) throw new ArgumentOutOfRangeException(nameof(market));
        var next = items.Where(x => x.Key.StartsWith(x.Request.Exchange + "_FO|", StringComparison.Ordinal) &&
            x.Key.Length <= 128 && x.Request.Segment == "FNO").Distinct().ToArray();
        if (next.Length > 100 || next.GroupBy(x => x.Key, StringComparer.Ordinal).Any(g => g.Select(x => x.Request).Distinct().Count() != 1))
            throw new InvalidDataException("Ambiguous or oversized display option subscriptions.");
        lock (sync)
        {
            markets[market] = next.ToDictionary(x => x.Key, x => x.Request, StringComparer.Ordinal);
            var retained = markets.Values.SelectMany(x => x.Values).ToHashSet();
            foreach (var request in quotes.Keys)
                if (!retained.Contains(request)) quotes.TryRemove(request, out _);
        }
    }

    internal IReadOnlyDictionary<string, GrowwQuoteRequest> Active()
    {
        lock (sync)
        {
            var pairs = markets.Values.SelectMany(x => x).ToArray();
            return pairs.GroupBy(x => x.Key, StringComparer.Ordinal)
                .Where(g => g.Select(x => x.Value).Distinct().Count() == 1)
                .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        }
    }

    internal void Observe(GrowwQuoteRequest request, decimal price, DateTimeOffset source, DateTimeOffset received)
    {
        if (price <= 0m || source > received || received - source > TimeSpan.FromSeconds(4) ||
            !Active().Values.Contains(request)) return;
        var value = new WorkspaceOptionMark(price, source, received);
        quotes.AddOrUpdate(request, value, (_, old) => source > old.Source || source == old.Source && received > old.Received ? value : old);
    }

    internal WorkspaceOptionMark? Read(GrowwQuoteRequest request, DateTimeOffset now, DateTimeOffset notBefore)
    {
        var value = ForDisplay(request, now, notBefore);
        return value is not null && now - value.Source <= TimeSpan.FromSeconds(4) &&
            now - value.Received <= TimeSpan.FromSeconds(4) ? value : null;
    }

    internal WorkspaceOptionMark? ForDisplay(GrowwQuoteRequest request, DateTimeOffset now, DateTimeOffset notBefore) =>
        quotes.TryGetValue(request, out var value) && value.Source >= notBefore && value.Received >= notBefore &&
        value.Source <= value.Received && value.Received <= now && Active().Values.Contains(request) ? value : null;
}

internal sealed record WorkspaceOptionMark(decimal Price, DateTimeOffset Source, DateTimeOffset Received);
