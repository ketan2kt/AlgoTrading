using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.Execution;

// The two existing audit writers use different timestamps. Only terminal
// no-signal receipts count. A snapshot, input wait or quote attempt is not
// a decision and must remain eligible for the normal recovery path.
internal static class CompletedEntryMinute
{
    internal static IQueryable<MarketStrategyAudit> NoSignal(IQueryable<MarketStrategyAudit> audits,
        string market, Guid underlyingId, DateTimeOffset open)
    {
        var nifty = market == "nifty";
        var stamp = nifty ? open.AddMinutes(1) : open;
        var outcome = nifty ? "EntryStage:NoSignal" : "NoSignal";
        return audits.Where(a => a.Market == market && a.UnderlyingInstrumentId == underlyingId &&
            a.CandleTimeUtc == stamp && a.Outcome == outcome);
    }
}
