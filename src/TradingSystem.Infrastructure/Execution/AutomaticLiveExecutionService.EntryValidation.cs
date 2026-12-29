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
            return (await EntryLedger.ReadAsync(db, """
                SELECT "OpenedAtUtc" FROM trading.market_paper_positions
                WHERE "Id" = $1 AND "Market" = $2 AND "Status" = 'Active'
                  AND "ExecutionInstrumentId" = $3 AND "Direction" = $4
                  AND "Quantity" = $5 AND "RemainingQuantity" = $5 AND "PartialExitQuantity" = 0
                  AND "StopLoss" = $6 AND ("InitialStopLoss" IS NULL OR "InitialStopLoss" = "StopLoss")
                """, r => (DateTimeOffset?)r.GetFieldValue<DateTimeOffset>(0), token,
                intent.SourceId, market, intent.InstrumentId, (int)intent.Direction, intent.Quantity,
                intent.StopLoss)).SingleOrDefault();
        }
        if (intent.SourceType != "NIFTY" || intent.Market != "NIFTY" || intent.IsSwing) return null;
        var prefix = intent.SourceId.ToString("N");
        // Read the latest stop and any size-changing/closing fills from one
        // snapshot on every recheck. Include legacy receipts without a signal.
        var entry = (await EntryLedger.ReadAsync(db, """
            SELECT e."PayloadJson", e."OccurredAtUtc",
                (SELECT a."ReasonsJson" FROM trading.market_strategy_audits a
                 WHERE a."Market" = 'nifty' AND a."Outcome" = $5
                   AND a."CandleTimeUtc" >= COALESCE(
                     (SELECT "MarketDataTimestampUtc" FROM trading.signals WHERE "Id" = $6),
                     '-infinity'::timestamptz)
                 ORDER BY a."CandleTimeUtc" DESC LIMIT 1)
            FROM trading.paper_broker_events e WHERE e."EventType" = 'OrderFilled' AND e."ClientReference" = $1
              AND NOT EXISTS (SELECT 1 FROM trading.paper_broker_events
                 WHERE "EventType" = 'OrderFilled' AND "ClientReference" IN ($2, $3, $4))
            ORDER BY e."Sequence" DESC LIMIT 1
            """, r => new { PayloadJson = r.GetString(0), OccurredAtUtc = r.GetFieldValue<DateTimeOffset>(1),
                Stop = r.IsDBNull(2) ? null : r.GetString(2) }, token,
            prefix + "-ENTRY", prefix + "-PARTIAL", prefix + "-ADDON", prefix + "-EXIT",
            NiftyProtectionHistory.Outcome(intent.SourceId), intent.SourceId)).SingleOrDefault();
        if (entry?.Stop is { } stop && (!TryReadDesiredStop(stop, out var desired) || desired != intent.StopLoss))
            return null;
        return entry is not null && TryReadPaperFilledQuantity(entry.PayloadJson, out var quantity) &&
            quantity == intent.Quantity ? entry.OccurredAtUtc : null;
    }

    private bool ExpiredPaperEntry(DateTimeOffset? opened, DateTimeOffset now) =>
        opened is null || opened > now || now - opened > TimeSpan.FromSeconds(options.Value.SignalMaximumAgeSeconds);
}
