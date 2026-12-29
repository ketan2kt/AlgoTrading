using System.Collections.Concurrent;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.MarketData;

// Reuse already received quotes. Never subscribes, polls a broker, changes the
// preferred strategy feed, or invents a fill at a crossed stop price.
internal sealed class ProtectionQuoteCache : IBrokerBookReceiptSink
{
    private readonly ConcurrentDictionary<(GrowwQuoteRequest, string), HistoricalQuoteObservation> observations = new();
    // Only active while an entry is awaiting a REST read. Never wait on the
    // feed thread, and never hand an unchecked receipt straight to an order.
    internal event Action<GrowwQuoteRequest, string>? BookUpdated;
    private HistoricalReplayQuote? sensexSpot;
    internal HistoricalReplayQuote? SensexSpot => Volatile.Read(ref sensexSpot);

    private readonly ConcurrentDictionary<GrowwQuoteRequest, (string Market, DateTimeOffset Until)> held = new();
    internal void WatchHeld(string market, GrowwQuoteRequest contract, DateTimeOffset now) =>
        held[contract] = (market, now.AddSeconds(6));

    internal IEnumerable<GrowwQuoteRequest> Held(string market, DateTimeOffset now)
    {
        foreach (var pair in held)
        {
            if (pair.Value.Until < now) held.TryRemove(pair);
            else if (pair.Value.Market == market) yield return pair.Key;
        }
    }

    public void ObserveBrokerBook(GrowwQuoteRequest contract, GrowwQuote book, DateTimeOffset receivedAt) =>
        Observe(new(Guid.Empty, receivedAt, contract, book)
        {
            Source = book.Source == "Upstox" ? HistoricalQuoteObservation.UpstoxSnapshot : HistoricalQuoteObservation.GrowwQuoteReceipt,
            BrokerObservedAtUtc = book.ObservedAtUtc
        });

    public void Observe(HistoricalQuoteObservation observation)
    {
        if (observation.Source == HistoricalQuoteObservation.GrowwRestFallback) return;
        if (observation.Request is { Exchange: "BSE", Segment: "CASH", TradingSymbol: "SENSEX" } &&
            observation.Source is "GrowwFeedSample" or HistoricalQuoteObservation.GrowwQuoteReceipt or HistoricalQuoteObservation.UpstoxSnapshot)
        {
            var next = HistoricalQuoteProjection.ToReplay(observation, "SENSEX");
            if (next.SourceAtUtc is { } stamp && stamp <= next.AvailableAtUtc && next.LastPrice > 0)
            {
                HistoricalReplayQuote? old;
                do
                {
                    old = SensexSpot;
                    if (old is not null && (old.SourceAtUtc > stamp ||
                        old.SourceAtUtc == stamp && old.AvailableAtUtc >= next.AvailableAtUtc)) break;
                } while (!ReferenceEquals(Interlocked.CompareExchange(ref sensexSpot, next, old), old));
            }
        }
        // The backup collector's raw GrowwQuote DTO can retain its default
        // provider. The archive envelope identifies the actual upstream feed.
        if (observation.Source == HistoricalQuoteObservation.UpstoxSnapshot && observation.Quote.Source != "Upstox" &&
            observation.Request is { Exchange: "NSE", Segment: "FNO", TradingSymbol: var symbol } &&
            symbol.Length > 5 && symbol.StartsWith("NIFTY", StringComparison.Ordinal) && char.IsAsciiDigit(symbol[5]) &&
            (symbol.EndsWith("CE", StringComparison.Ordinal) || symbol.EndsWith("PE", StringComparison.Ordinal)))
            observation = observation with { Quote = observation.Quote with { Source = "Upstox" } };
        var key = (observation.Request, observation.Quote.Source);
        observations.AddOrUpdate(key, observation, (_, old) =>
        {
            var source = GrowwQuoteTimestamp.ToUtc(observation.Quote.LastTradeTimeEpochMilliseconds);
            var prior = GrowwQuoteTimestamp.ToUtc(old.Quote.LastTradeTimeEpochMilliseconds);
            if (source is not null && prior is not null && source < prior) return old;
            // A batch can carry two prints stamped with the same local clock.
            // Prefer only a demonstrably newer exchange print in that tie.
            if (observation.ReceivedAtUtc == old.ReceivedAtUtc && source > prior) return observation;
            return observation.ReceivedAtUtc > old.ReceivedAtUtc ? observation : old;
        });
        BookUpdated?.Invoke(observation.Request, observation.Quote.Source);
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
