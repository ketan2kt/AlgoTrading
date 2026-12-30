namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class NiftyDecisionFeed
{
    private DateTimeOffset niftyHandoff, sensexHandoff;
    private readonly ReturnProof niftyReturn = new(), sensexReturn = new();

    // A successful background quote/history probe alone says nothing about
    // delivery at the minute boundary. A healthy replacement must not be
    // displaced after a missed close until the primary catches up twice.
    internal sealed class ReturnProof
    {
        private DateTimeOffset failed, last;
        private bool consecutive;
        internal void Switched(string to, DateTimeOffset end)
        {
            failed = to == "Upstox" ? end : default;
            last = default;
            consecutive = false;
        }

        internal void Timely(DateTimeOffset end)
        {
            if (failed == default || end <= failed || end <= last) return;
            consecutive = last == end.AddMinutes(-1);
            last = end;
        }

        internal bool CanReturn(DateTimeOffset now) =>
            failed == default || failed.UtcDateTime.Date != now.UtcDateTime.Date ||
            consecutive && last == NiftyClosedMinuteRefresh.CloseAt(now);
    }

    internal bool CanReturnToPrimary(string market)
    {
        lock (sync) return (market == "NIFTY" ? niftyReturn : sensexReturn).CanReturn(clock.GetUtcNow());
    }

    internal bool HasStreamClose(bool isSensex, DateTimeOffset end, DateTimeOffset now)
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
    internal string? Standby(bool isSensex, string current, DateTimeOffset end, Guid? missingFuture = null)
    {
        var now = clock.GetUtcNow();
        var market = isSensex ? "SENSEX" : "NIFTY";
        var other = current == "Groww" ? "Upstox" : "Groww";
        if (routing == null || now < end.AddMilliseconds(200) || now >= end.AddSeconds(4) ||
            routing.GetSource(market) != current || !routing.IsReady(market, other)) return null;
        if (missingFuture is { } contract)
        {
            // Only for an unfinished Sensex pass. A cash close alone or an
            // isolated futures print cannot move an already working route.
            if (!isSensex || contract == Guid.Empty || now < end.AddMilliseconds(450) ||
                !For(other).HasStreamClose(true, end, now)) return null;
            lock (sync)
                return sensexHandoff < end && sensexFutures.GetValueOrDefault(other) == (contract, end) &&
                    sensexFutures.GetValueOrDefault(current) != (contract, end) ? other : null;
        }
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
        var now = clock.GetUtcNow();
        if (now >= end && now < end.AddMilliseconds(300))
        {
            var primaryFeed = For("Groww");
            var timelyNifty = routing.IsReady("NIFTY", "Groww") && primaryFeed.HasStreamClose(false,end,now);
            var timelySensex = routing.IsReady("SENSEX", "Groww") && primaryFeed.HasStreamClose(true,end,now);
            lock (sync)
            {
                if (timelyNifty) niftyReturn.Timely(end);
                if (timelySensex) sensexReturn.Timely(end);
            }
        }
        if (Standby(false, routing.Source, end) != null) ready.Writer.TryWrite(true);
        var current = routing.GetSource("SENSEX");
        if (Standby(true, current, end) != null)
        {
            sensexReady.Writer.TryWrite(true);
            return;
        }
        // A verified standby future can commit before the 450 ms guard.
        // The first wake is then too early, and the ordinary cash check
        // above stays false when current cash is already present. Re-wake
        // only on the existing pulses, never switch or select from here.
        if (now < end.AddMilliseconds(450)) return;
        var other = current == "Groww" ? "Upstox" : "Groww";
        (Guid Id, DateTimeOffset Close) saved;
        lock (sync) saved = sensexFutures.GetValueOrDefault(other);
        if (saved.Close == end && Standby(true, current, end, saved.Id) != null)
            sensexReady.Writer.TryWrite(true);
    }

    internal async Task<bool> HandoffAsync(bool isSensex, string current, DateTimeOffset end, CancellationToken token,
        Guid? missingFuture = null)
    {
        if (routing == null || Standby(isSensex, current, end, missingFuture) is not { } other) return false;
        var market = isSensex ? "SENSEX" : "NIFTY";
        var changed = await routing.HandoffAsync(market, other,
            () => Standby(isSensex, current, end, missingFuture) == other, token);
        if (changed)
        {
            lock (sync)
            {
                if (isSensex) sensexHandoff = end;
                else niftyHandoff = end;
                (isSensex ? sensexReturn : niftyReturn).Switched(other, end);
            }
        }
        return changed;
    }
}
