namespace TradingSystem.Infrastructure.MarketData;

// One instance per market and channel; only the timer calls TryStartRenewal.
internal sealed class GrowwOptionFeedRecovery(bool futuresPressure = false)
{
    private static readonly TimeSpan India = TimeSpan.FromHours(5.5);
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan MinimumRenewalInterval = TimeSpan.FromSeconds(30);
    private long latestSourceTicks;
    private long lastRenewedSource = -1;
    private DateTimeOffset? lastRenewal;
    private GrowwFeedPoint? lastPrice;
    private long movingAtTicks;

    // Each futures channel has exactly one subscriber. Do not let a frozen
    // counter with fresh publication times mask a failed price subscription.
    public void ObserveFuture(string kind, GrowwFeedPoint point, DateTimeOffset received)
    {
        if (point.SourceAtUtc > received || received - point.SourceAtUtc > TimeSpan.FromSeconds(4)) return;
        if (kind == "price" && point.Last > 0 && point.Volume > 0)
        {
            var prior = lastPrice;
            if (prior != null && point.SourceAtUtc < prior.SourceAtUtc) return;
            lastPrice = point;
            if (point.Volume != prior?.Volume)
                Observe(point.SourceAtUtc, received);
            else if (prior != null && point.SourceAtUtc > prior.SourceAtUtc && point.Last == prior.Last &&
                     point.AggregateBid > 0 && point.AggregateAsk > 0 &&
                     prior.AggregateBid > 0 && prior.AggregateAsk > 0 &&
                     (point.AggregateBid != prior.AggregateBid || point.AggregateAsk != prior.AggregateAsk))
                Interlocked.Exchange(ref movingAtTicks, point.SourceAtUtc.UtcTicks);
        }
        else if (kind == "depth" && point.Bid > 0 && point.Offer > point.Bid &&
                 point.BidQuantity > 0 && point.OfferQuantity > 0)
            Observe(point.SourceAtUtc, received);
    }

    public void Observe(DateTimeOffset source, DateTimeOffset received)
    {
        if (source > received || received - source > TimeSpan.FromSeconds(30)) return;
        var ticks = source.UtcTicks;
        var previous = Interlocked.Read(ref latestSourceTicks);
        while (ticks > previous)
        {
            var current = Interlocked.CompareExchange(ref latestSourceTicks, ticks, previous);
            if (current == previous) break;
            previous = current;
        }
    }

    public bool TryStartRenewal(DateTimeOffset subscribed, DateTimeOffset now)
    {
        var local = now.ToOffset(India);
        var open = new DateTimeOffset(local.Date.AddHours(9).AddMinutes(15), India);
        if (now < open || TimeOnly.FromDateTime(local.DateTime) >= new TimeOnly(15, 30)) return false;
        var source = Interlocked.Read(ref latestSourceTicks);
        var started = Math.Max(open.UtcTicks, subscribed.UtcTicks);
        // Changing interest on this very price topic proves delivery, NOT a trade.
        // Bridge only a short pause. At 30 s a frozen counter still needs recovery
        // unless the caller has independent same-contract confirmation.
        var moving = Interlocked.Read(ref movingAtTicks);
        if (futuresPressure && moving > Math.Max(started, source) && moving <= now.UtcTicks &&
            now.UtcTicks - moving <= TimeSpan.FromSeconds(4).Ticks &&
            now.UtcTicks - source < MinimumRenewalInterval.Ticks) return false;
        if (now.UtcTicks - Math.Max(started, source) < Silence.Ticks ||
            (!futuresPressure && source == lastRenewedSource) ||
            (lastRenewal is { } previous && now - previous < MinimumRenewalInterval)) return false;
        lastRenewedSource = source;
        lastRenewal = now;
        return true;
    }
}
