using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomaticLiveExecutionService
{
    // A lost response or reference lookup need not strand a reduced/cancelled
    // stop if the account book positively identifies a terminal sale. Absence
    // in both views is still unknown: never speculate by sending a second sell.
    private async Task<BrokerOrderSnapshot?> ReadReservedSaleAsync(TradingDbContext db, LiveExecutionIntent intent,
        string reference, int quantity, CancellationToken token)
    {
        var contract = await db.Instruments.AsNoTracking().SingleAsync(i => i.Id == intent.InstrumentId, token);
        if (await OwnIntents(db).AnyAsync(i => i.Id != intent.Id && i.InstrumentId == intent.InstrumentId &&
            i.Status != "Closed" && i.Status != "Rejected", token)) return null;
        var book = await broker.ReadAccountAsync(token);
        var now = timeProvider.GetUtcNow();
        var sale = book.Orders.SingleOrDefault(o => o.Reference == reference);
        if (sale == null || book.ObservedAt > now || now - book.ObservedAt > TimeSpan.FromSeconds(5) ||
            string.IsNullOrWhiteSpace(sale.Id) || sale.Id == intent.ProtectionId ||
            sale.Symbol != contract.TradingSymbol || sale.Exchange != contract.Exchange ||
            sale.Direction != Direction.Sell || sale.Product != "NRML" || sale.Quantity != quantity ||
            sale.Filled < 0 || sale.Filled > quantity || sale.CreatedAt < intent.CreatedAtUtc.AddSeconds(-1) ||
            sale.State is not (OrderState.Filled or OrderState.Cancelled or OrderState.RejectedByBroker) ||
            sale.State == OrderState.Filled && sale.Filled != quantity ||
            sale.State == OrderState.RejectedByBroker && sale.Filled != 0 ||
            book.Orders.Any(o => o.Symbol == sale.Symbol && o.Exchange == sale.Exchange &&
                o.Id != intent.ProtectionId && o.State is not (OrderState.Cancelled or OrderState.Filled or OrderState.RejectedByBroker)) ||
            book.Positions.Where(p => p.Symbol == sale.Symbol && p.Exchange == sale.Exchange && p.Product == "NRML")
                .Sum(p => p.Quantity) != intent.FilledQuantity - sale.Filled ||
            await AvailableManagedQuantityAsync(db, intent, token) != intent.FilledQuantity - sale.Filled)
            return null;
        return new(reference, sale.Id, contract.Id, Direction.Sell, quantity, sale.Filled, null, sale.State, book.ObservedAt);
    }

    private async Task ReconcileExternalExitsAsync(TradingDbContext db, CancellationToken token)
    {
        var all = await OwnIntents(db).Where(i => i.Status != "Rejected" &&
            (i.Status != "Closed" || i.CreatedAtUtc >= timeProvider.GetUtcNow().AddDays(-1))).ToListAsync(token);
        var candidates = all.Where(i => i.Status is "Protected" or "ProtectedScaleMismatch" or "FinalExitPending").ToArray();
        if (candidates.Length == 0) return;
        // Failure here deliberately prevents this cycle from issuing lifecycle
        // actions. Existing confirmed broker stops remain in place.
        var snapshot = await broker.ReadAccountAsync(token);
        var references = all.SelectMany(i => new[] { i.ClientReference,
            ProtectionReference(i), Reference("LR", i.Id), Reference("LX", i.SourceId),
            Reference("LA", i.SourceId), Reference("LQ", i.SourceId), i.SwingExitReference ?? "" }).ToHashSet(StringComparer.Ordinal);
        foreach (var intent in candidates)
        {
            if (intent.IsSwing && (!TradingSystem.Application.Execution.SwingAutomationPolicy.ExchangeOpen(timeProvider.GetUtcNow()) ||
                SwingProtectionNeedsRenewal(intent, timeProvider.GetUtcNow()))) continue;
            var instrument = await db.Instruments.AsNoTracking().SingleAsync(i => i.Id == intent.InstrumentId, token);
            var owners = all.Count(i => i.InstrumentId == intent.InstrumentId && i.Status != "Closed");
            try
            {
                var previousError = intent.LastError;
                var externalBefore = intent.ExternalExitQuantity;
                var okay = await LiveExternalExitReconciler.ReconcileAsync(intent, instrument.TradingSymbol,
                    instrument.Exchange, snapshot, owners, references, broker,
                    async ct => { await db.SaveChangesAsync(ct); }, token,
                    all.Where(i => i.InstrumentId == intent.InstrumentId && i.Status != "Closed").Sum(i => i.FilledQuantity),
                    (verifiedStop, ct) => intent.ExternalExitQuantity == externalBefore && verifiedStop != null
                        ? TryRecordLiveEventAsync(db, intent, "WorkingStopVerified", new { verifiedStop }, ct)
                        : TryRecordLiveEventAsync(db, intent, "ExternalExitReconciled",
                        new { intent.ExternalExitQuantity, remaining = intent.FilledQuantity,
                            verifiedStop,
                            reason = $"Exited in {broker.Broker}; paper simulation unchanged.",
                            scaling = "Further automatic scaling held; remaining SL and final exit stay managed." }, ct));
                if (!okay && intent.LastError != previousError)
                    await TryRecordLiveEventAsync(db, intent, intent.HasProtectionWarning ?
                        "WorkingStopUnverified" : "ExternalExitNeedsReconciliation",
                        new { intent.LastError }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                intent.BeginExternalReconciliation();
                intent.RecordExitUncertainty("External-exit verification incomplete; automatic actions held.");
                await db.SaveChangesAsync(token);
                LogCycleFailed(logger, exception);
            }
        }
    }
}
