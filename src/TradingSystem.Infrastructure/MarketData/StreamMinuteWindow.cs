using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.MarketData;

// Direct, timestamped live prices only. Two buckets keep the closing minute
// readable even when the next minute has already started. Never persist these
// stream bars over native history. A snapshot cannot seed a trading minute.
internal sealed class StreamMinuteWindow(bool needsVolume)
{
    private sealed class Bucket(DateTimeOffset start, DateTimeOffset stamp, decimal price, long? baseline)
    {
        internal readonly DateTimeOffset Start = start;
        internal readonly DateTimeOffset First = stamp;
        internal DateTimeOffset Last = stamp;
        internal DateTimeOffset Trade;
        internal decimal Open = price;
        internal decimal High = price, Low = price, Close = price;
        internal int Samples;
        internal bool Broken, CoverageGap;
        internal long? Total;
        internal long? Baseline = baseline;
    }

    private Bucket? active, previous;
    private GrowwFutureParts? parts;

    internal void Reset()
    {
        active = previous = null;
        parts = null;
    }

    internal void AddGroww(DateTimeOffset at, DateTimeOffset received, decimal? price, long? total)
    {
        if (!needsVolume || at > received || received - at > TimeSpan.FromSeconds(2) ||
            !IndexEntrySession.Regular(at)) return;
        (parts ??= new()).Add(at, received, price, total);
    }

    internal string Summary(DateTimeOffset end)
    {
        if (parts != null) return parts.Summary(end);
        var b = active?.Start == end.AddMinutes(-1) ? active : previous;
        if (b == null || b.Start != end.AddMinutes(-1)) return "missing";
        return FormattableString.Invariant(
            $"{b.Samples} prints,start+{(int)(b.First-b.Start).TotalMilliseconds},end-{(int)(end-b.Last).TotalMilliseconds},gap={b.Broken || b.CoverageGap},volume={!needsVolume || b.Total>b.Baseline}");
    }

    internal void Add(DateTimeOffset at, DateTimeOffset received, decimal price, long? cumulative,
        DateTimeOffset? lastTrade = null)
    {
        if (price <= 0 || at > received || received - at > TimeSpan.FromSeconds(2) ||
            needsVolume && (cumulative is not > 0 || lastTrade == null || lastTrade > at)) return;
        var open = NiftyClosedMinuteRefresh.CloseAt(at);
        if (!IndexEntrySession.Regular(open)) return;
        if (active != null && at < active.Last)
        {
            if (active.Start == open) active.Broken = true;
            else if (previous?.Start == open)
            {
                previous.Broken = true;
                if (needsVolume) active.Broken = true;
            }
            return;
        }
        if (active == null || active.Start != open)
        {
            previous = active;
            long? baseline = previous != null && previous.Start.AddMinutes(1) == open &&
                open - previous.Last <= TimeSpan.FromSeconds(2) ? previous.Total : null;
            active = new(open, at, needsVolume ? 0 : price, baseline);
        }
        var b = active;
        if (at - b.Last > TimeSpan.FromSeconds(4))
        {
            // An unchanged exchange total AND last trade prove no intervening
            // futures trades. Cash has no such proof and never uses this rule.
            if (!needsVolume || b.Total != cumulative || b.Trade != lastTrade || b.Close != price)
                b.CoverageGap = true;
        }
        if (needsVolume && cumulative < (b.Total ?? b.Baseline)) b.Broken = true;
        if (b.Samples == 0 || at > b.Last) b.Samples++;
        b.Last = at;
        if (needsVolume && lastTrade is { } traded)
        {
            // The exchange book still reports the same last trade when no one
            // trades. A fresh cumulative total confirms volume, not a new price.
            if (traded < b.Trade) b.Broken = true;
            b.Trade = traded;
            if (traded < open)
            {
                if (traded < open.AddMinutes(-1) || b.Open != 0) b.Broken = true;
                if (previous?.Start == open.AddMinutes(-1) && previous.Total != cumulative)
                    previous.Broken = true;
                b.Baseline = b.Total = cumulative;
                return;
            }
            if (b.Open == 0) b.Open = b.High = b.Low = price;
        }
        b.High = Math.Max(b.High, price);
        b.Low = Math.Min(b.Low, price);
        b.Close = price;
        b.Total = cumulative;
    }

    // Repair an interior futures coverage gap only with the broker's matching
    // live I1 prefix AND its exact session-volume delta. This never closes
    // the minute, changes its boundary or overrides an integrity failure.
    internal void Reconcile(DateTimeOffset start, DateTimeOffset published, decimal open,
        decimal high, decimal low, decimal close, long volume)
    {
        var b = active;
        if (!needsVolume || b == null || !b.CoverageGap || b.Broken || b.Start != start ||
            b.Last != published || published >= start.AddMinutes(1) || b.Baseline is not { } baseline ||
            volume <= 0 || b.Total - baseline != volume || b.Close != close || b.Open != open ||
            low <= 0 || low > b.Low || high < b.High) return;
        b.High = high;
        b.Low = low;
        b.CoverageGap = false;
    }

    internal NiftyDecisionFeed.Bar? Read(DateTimeOffset end, DateTimeOffset now)
    {
        if (now < end || now - end >= TimeSpan.FromMinutes(1) ||
            end != NiftyClosedMinuteRefresh.CloseAt(end)) return null;
        if (parts != null) return parts.Read(end, now);
        var start = end.AddMinutes(-1);
        var b = active?.Start == start ? active : previous;
        if (b == null || b.Start != start || b.Broken || b.CoverageGap || b.Open <= 0 || b.Samples < 16 ||
            b.First - start > TimeSpan.FromSeconds(2) || end - b.Last > TimeSpan.FromSeconds(2)) return null;
        // Subtract the last exchange cumulative total BEFORE this minute.
        // Never sum repeated quantities or assign the next tick's volume backwards.
        long volume = 0;
        if (needsVolume)
        {
            if (b.Baseline is not { } baseline || b.Total is not { } total || total <= baseline) return null;
            volume = total - baseline;
        }
        return new(start, b.Last, b.Open, b.High, b.Low, b.Close, volume, Confirmed: true);
    }
}
