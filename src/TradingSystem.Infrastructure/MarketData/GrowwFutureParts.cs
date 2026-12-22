namespace TradingSystem.Infrastructure.MarketData;

// Groww publishes price and cumulative volume independently. Measure coverage
// independently as well: never create a print at the time of a volume update.
internal sealed class GrowwFutureParts
{
    private readonly StreamMinuteWindow prices = new(false);
    private sealed class Totals(DateTimeOffset start, DateTimeOffset at, long? baseline)
    {
        internal readonly DateTimeOffset Start = start, First = at;
        internal readonly long? Baseline = baseline;
        internal DateTimeOffset Last = at;
        internal long Total;
        internal int Count;
        internal bool Broken;
    }
    private Totals? previous, active;

    internal void Add(DateTimeOffset at, DateTimeOffset received, decimal? price, long? cumulative)
    {
        if (price is > 0) prices.Add(at, received, price.Value, null);
        if (cumulative is not > 0) return;
        var start = NiftyClosedMinuteRefresh.CloseAt(at);
        if (active != null && at < active.Last)
        {
            if (active.Start == start) active.Broken = true;
            if (previous?.Start == start) previous.Broken = active.Broken = true;
            return;
        }
        if (active?.Start != start)
        {
            previous = active;
            active = new(start, at, previous?.Start == start.AddMinutes(-1) &&
                start - previous.Last <= TimeSpan.FromSeconds(2) ? previous.Total : null);
        }
        var b = active;
        if (at - b.Last > TimeSpan.FromSeconds(4) || cumulative < (b.Count == 0 ? b.Baseline : b.Total))
            b.Broken = true;
        if (b.Count == 0 || at > b.Last) b.Count++;
        b.Last = at;
        b.Total = cumulative.Value;
    }

    private Totals? For(DateTimeOffset start) =>
        active?.Start == start ? active : previous?.Start == start ? previous : null;

    internal string Summary(DateTimeOffset end)
    {
        var b = For(end.AddMinutes(-1));
        return FormattableString.Invariant(
            $"{prices.Summary(end)},totals={b?.Count ?? 0},volumeGap={b?.Broken},baseline={b?.Baseline != null}");
    }

    internal NiftyDecisionFeed.Bar? Read(DateTimeOffset end, DateTimeOffset now)
    {
        var b = For(end.AddMinutes(-1));
        if (b is not { Broken: false, Count: >= 16, Baseline: { } baseline } ||
            b.Total <= baseline || b.First - b.Start > TimeSpan.FromSeconds(2) ||
            end - b.Last > TimeSpan.FromSeconds(2)) return null;
        var bar = prices.Read(end, now);
        return bar == null ? null : bar with { Volume = b.Total - baseline };
    }
}
