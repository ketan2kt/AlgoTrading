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
        internal readonly decimal Open = price;
        internal decimal High = price, Low = price, Close = price;
        internal int Samples;
        internal bool Broken;
        internal long? Total;
        internal readonly long? Baseline = baseline;
    }

    private Bucket? active, previous;

    internal void Reset() => active = previous = null;

    internal string Summary(DateTimeOffset end)
    {
        var b = active?.Start == end.AddMinutes(-1) ? active : previous;
        if (b == null || b.Start != end.AddMinutes(-1)) return "missing";
        return FormattableString.Invariant(
            $"{b.Samples} prints,start+{(int)(b.First-b.Start).TotalMilliseconds},end-{(int)(end-b.Last).TotalMilliseconds},gap={b.Broken},volume={!needsVolume || b.Total>b.Baseline}");
    }

    internal void Add(DateTimeOffset at, DateTimeOffset received, decimal price, long? cumulative)
    {
        if (price <= 0 || at > received || received - at > TimeSpan.FromSeconds(2) ||
            needsVolume && cumulative is not > 0) return;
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
            active = new(open, at, price, baseline);
        }
        var b = active;
        if (at - b.Last > TimeSpan.FromSeconds(4) ||
            needsVolume && cumulative < (b.Total ?? b.Baseline)) b.Broken = true;
        if (b.Samples == 0 || at > b.Last) b.Samples++;
        b.Last = at;
        b.High = Math.Max(b.High, price);
        b.Low = Math.Min(b.Low, price);
        b.Close = price;
        b.Total = cumulative;
    }

    internal NiftyDecisionFeed.Bar? Read(DateTimeOffset end, DateTimeOffset now)
    {
        if (now < end || now - end >= TimeSpan.FromMinutes(1) ||
            end != NiftyClosedMinuteRefresh.CloseAt(end)) return null;
        var start = end.AddMinutes(-1);
        var b = active?.Start == start ? active : previous;
        if (b == null || b.Start != start || b.Broken || b.Samples < 16 ||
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
