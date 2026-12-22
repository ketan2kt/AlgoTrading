namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class NiftyDecisionFeed
{
    private DateTimeOffset niftyHandoff, sensexHandoff;

    private bool HasStreamClose(bool isSensex, DateTimeOffset end, DateTimeOffset now)
    {
        lock (sync)
        {
            return isSensex
                ? Closed(sensexBar, sensexWindow, now)?.Start.AddMinutes(1) == end
                : futureKey != null && ClosedPair(now) && Usable(spot, now) && spot!.SourceTimestampUtc >= end;
        }
    }

    // Do not switch on a lone price, for an already delivered minute, or on
    // a cold route. The entry lane rechecks before persisting the route.
    internal string? Standby(bool isSensex, string current, DateTimeOffset end)
    {
        var now = clock.GetUtcNow();
        var market = isSensex ? "SENSEX" : "NIFTY";
        var other = current == "Groww" ? "Upstox" : "Groww";
        if (routing == null || now < end.AddMilliseconds(300) || now >= end.AddSeconds(1) ||
            routing.GetSource(market) != current || !routing.IsReady(market, other)) return null;
        lock (sync)
        {
            if (isSensex ? sensexHandoff >= end || sensexStored == end && sensexStoredSource == current :
                niftyHandoff >= end || storedClose == end && storedProvider == current) return null;
        }
        return !For(current).HasStreamClose(isSensex, end, now) && For(other).HasStreamClose(isSensex, end, now)
            ? other : null;
    }

    internal void WakeStandby(DateTimeOffset end)
    {
        if (routing == null) return;
        if (Standby(false, routing.Source, end) != null) ready.Writer.TryWrite(true);
        if (Standby(true, routing.GetSource("SENSEX"), end) != null) sensexReady.Writer.TryWrite(true);
    }

    internal async Task<bool> HandoffAsync(bool isSensex, string current, DateTimeOffset end, CancellationToken token)
    {
        if (routing == null || Standby(isSensex, current, end) is not { } other) return false;
        var market = isSensex ? "SENSEX" : "NIFTY";
        var changed = await routing.HandoffAsync(market, other,
            () => Standby(isSensex, current, end) == other, token);
        if (changed)
        {
            lock (sync)
            {
                if (isSensex) sensexHandoff = end;
                else niftyHandoff = end;
            }
        }
        return changed;
    }
}
