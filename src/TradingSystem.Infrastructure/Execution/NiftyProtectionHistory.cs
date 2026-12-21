using Microsoft.EntityFrameworkCore;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

/// <summary>
/// A stop receipt cannot predate the signal it protects. Bound the first
/// (usually empty) lookup with the existing (Market, CandleTimeUtc) index.
/// Never use the current session or live submission time as the boundary:
/// a recovered trade can already have a tighter stop from an earlier session.
/// </summary>
internal static class NiftyProtectionHistory
{
    internal static string Outcome(Guid signalId) => $"LiveProtectionDesired:{signalId:N}";

    internal static IQueryable<string> Latest(TradingDbContext db, Guid signalId, DateTimeOffset? signalAt = null)
    {
        var outcome = Outcome(signalId);
        var rows = db.MarketStrategyAudits.AsNoTracking().Where(a =>
            a.Market == "nifty" && a.Outcome == outcome);
        // The live mirror only has a source ID. Resolve the original signal
        // in the same statement. Keep legacy receipts if the source is absent.
        rows = signalAt is { } from
            ? rows.Where(a => a.CandleTimeUtc >= from)
            : rows.Where(a => a.CandleTimeUtc >= (db.Signals.Where(s => s.Id == signalId)
                .Select(s => (DateTimeOffset?)s.MarketDataTimestampUtc).FirstOrDefault() ?? DateTimeOffset.MinValue));
        return rows.OrderByDescending(a => a.CandleTimeUtc).Select(a => a.ReasonsJson).Take(1);
    }
}
