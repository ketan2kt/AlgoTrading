using System.Collections.Concurrent;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// Reuse already received quotes. Never subscribes, polls a broker, changes the
// preferred strategy feed, or invents a fill at a crossed stop price.
internal sealed class ProtectionQuoteCache
{
    private readonly ConcurrentDictionary<(GrowwQuoteRequest, string), HistoricalQuoteObservation> observations = new();

    public void Observe(HistoricalQuoteObservation observation)
    {
        if (observation.Source == HistoricalQuoteObservation.GrowwRestFallback) return;
        var key = (observation.Request, observation.Quote.Source);
        observations.AddOrUpdate(key, observation, (_, old) =>
        {
            var source = GrowwQuoteTimestamp.ToUtc(observation.Quote.LastTradeTimeEpochMilliseconds);
            var prior = GrowwQuoteTimestamp.ToUtc(old.Quote.LastTradeTimeEpochMilliseconds);
            if (source is not null && prior is not null && source < prior) return old;
            return observation.ReceivedAtUtc > old.ReceivedAtUtc ? observation : old;
        });
    }

    public bool TryGet(GrowwQuoteRequest request, DateTimeOffset now, out GrowwQuote quote, DateTimeOffset? notBefore = null)
    {
        var available = TryGetObservation(request, now, out var observation, notBefore);
        quote = observation?.Quote!;
        return available;
    }

    internal bool TryGetObservation(GrowwQuoteRequest request, DateTimeOffset now,
        out HistoricalQuoteObservation observation, DateTimeOffset? notBefore = null, string? requiredSource = null)
    {
        var candidate = observations.Where(x => x.Key.Item1 == request).Select(x => x.Value)
            .Where(x => (requiredSource is null || x.Quote.Source == requiredSource) &&
                Valid(x, now) && (notBefore is null || x.ReceivedAtUtc >= notBefore &&
                GrowwQuoteTimestamp.ToUtc(x.Quote.LastTradeTimeEpochMilliseconds) >= notBefore))
            .OrderByDescending(x => GrowwQuoteTimestamp.ToUtc(x.Quote.LastTradeTimeEpochMilliseconds))
            .ThenByDescending(x => x.ReceivedAtUtc).FirstOrDefault();
        observation = candidate!;
        return candidate is not null;
    }

    // Display-only access. Keep original receipt/source clocks even when stale;
    // callers must not price a position from a non-Fresh result.
    internal HistoricalQuoteObservation? ForDisplay(GrowwQuoteRequest request, DateTimeOffset now, DateTimeOffset notBefore)
    {
        var candidates = observations.Where(x => x.Key.Item1 == request).Select(x => x.Value)
            .Where(x => x.ReceivedAtUtc >= notBefore && x.ReceivedAtUtc <= now &&
                GrowwQuoteTimestamp.ToUtc(x.Quote.LastTradeTimeEpochMilliseconds) is { } source &&
                source >= notBefore && source <= x.ReceivedAtUtc)
            .OrderByDescending(x => GrowwQuoteTimestamp.ToUtc(x.Quote.LastTradeTimeEpochMilliseconds))
            .ThenByDescending(x => x.ReceivedAtUtc).ToArray();
        return candidates.FirstOrDefault(x => Valid(x, now)) ?? candidates.FirstOrDefault();
    }
    internal static bool IsFresh(HistoricalQuoteObservation observation, DateTimeOffset now) => Valid(observation, now);

    private static bool Valid(HistoricalQuoteObservation observation, DateTimeOffset now)
    {
        var quote = observation.Quote;
        var source = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds);
        return observation.ReceivedAtUtc <= now && now - observation.ReceivedAtUtc <= TimeSpan.FromSeconds(4) &&
            source is { } at && at <= observation.ReceivedAtUtc && now - at <= TimeSpan.FromSeconds(30) &&
            quote.LastPrice > 0 && quote.BidPrice is > 0 && quote.OfferPrice >= quote.BidPrice &&
            quote.BidQuantity is > 0 && quote.OfferQuantity is > 0;
    }
}
