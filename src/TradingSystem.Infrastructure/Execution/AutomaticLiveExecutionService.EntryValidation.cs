using Microsoft.EntityFrameworkCore;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomaticLiveExecutionService
{
    private sealed class EntryWithdrawnException(string message) : InvalidOperationException(message);

    // Never open the original quantity after a scale action. Buying the
    // remaining quantity instead would reapply the same partial during sync.
    private static async Task<DateTimeOffset?> UnchangedPaperEntryAsync(TradingDbContext db,
        LiveExecutionIntent intent, CancellationToken token)
    {
        if (intent.SourceType == "MARKET_POSITION")
        {
            var market = (intent.IsSwing ? "swing-" : "") + intent.Market.ToLowerInvariant();
            return await db.MarketPaperPositions.AsNoTracking()
                .Where(p => p.Id == intent.SourceId && p.Market == market && p.Status == "Active" &&
                            p.ExecutionInstrumentId == intent.InstrumentId && p.Direction == intent.Direction &&
                            p.Quantity == intent.Quantity && p.RemainingQuantity == intent.Quantity &&
                            p.PartialExitQuantity == 0 && p.StopLoss == intent.StopLoss &&
                            (p.InitialStopLoss == null || p.InitialStopLoss == p.StopLoss))
                .Select(p => (DateTimeOffset?)p.OpenedAtUtc).SingleOrDefaultAsync(token);
        }
        if (intent.SourceType != "NIFTY" || intent.Market != "NIFTY" || intent.IsSwing) return null;
        var prefix = intent.SourceId.ToString("N");
        var stop = await NiftyProtectionHistory.Latest(db, intent.SourceId).FirstOrDefaultAsync(token);
        if (stop is not null && (!TryReadDesiredStop(stop, out var desired) || desired != intent.StopLoss))
            return null;
        var fills = db.PaperBrokerEvents.AsNoTracking().Where(e => e.EventType == "OrderFilled");
        var entry = await fills.Where(e => e.ClientReference == prefix + "-ENTRY" &&
                !fills.Any(a => a.ClientReference == prefix + "-PARTIAL" || a.ClientReference == prefix + "-ADDON" ||
                                a.ClientReference == prefix + "-EXIT"))
            .OrderByDescending(e => e.Sequence).Select(e => new { e.PayloadJson, e.OccurredAtUtc })
            .FirstOrDefaultAsync(token);
        return entry is not null && TryReadPaperFilledQuantity(entry.PayloadJson, out var quantity) &&
            quantity == intent.Quantity ? entry.OccurredAtUtc : null;
    }

    private bool ExpiredPaperEntry(DateTimeOffset? opened, DateTimeOffset now) =>
        opened is null || opened > now || now - opened > TimeSpan.FromSeconds(options.Value.SignalMaximumAgeSeconds);
}
