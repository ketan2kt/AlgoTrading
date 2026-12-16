using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomaticLiveExecutionService
{
    internal enum StopAction { Hold, Confirm, Closed, Restore }

    internal static StopAction AssessInitialStop(LiveExecutionIntent intent, Instrument contract,
        LiveAccountSnapshot account, BrokerOrderSnapshot? lookup, DateTimeOffset now)
    {
        var quantity = intent.FilledQuantity;
        var date = SwingAutomationPolicy.India(now).Date;
        if (intent.ExecutionBroker != "Groww" || intent.IsSwing || intent.Direction != Direction.Buy ||
            intent.ProtectionId != null || intent.ExternalReconciliationPending || intent.StopLoss <= .05m ||
            intent.Status is not ("ProtectionSubmitting" or "ProtectionRecoverySubmitting" or "PartiallyFilled" or "FilledUnprotected") ||
            contract.Id != intent.InstrumentId || contract.LotSize <= 0 || quantity <= 0 ||
            quantity > intent.Quantity || quantity % contract.LotSize != 0 ||
            string.IsNullOrWhiteSpace(intent.BrokerOrderId) || SwingAutomationPolicy.India(intent.CreatedAtUtc).Date != date ||
            account.ObservedAt > now || now - account.ObservedAt > TimeSpan.FromSeconds(5))
            return StopAction.Hold;

        bool Matches(LiveAccountOrder o) => o.Symbol == contract.TradingSymbol && o.Exchange == contract.Exchange;
        var entry = account.Orders.SingleOrDefault(o => o.Id == intent.BrokerOrderId || o.Reference == intent.ClientReference);
        if (entry == null || entry.Id != intent.BrokerOrderId || entry.Reference != intent.ClientReference ||
            !Matches(entry) || entry.Product != "NRML" || entry.Direction != Direction.Buy ||
            entry.Quantity != intent.Quantity || entry.Filled != quantity ||
            entry.State != (quantity == intent.Quantity ? OrderState.Filled : OrderState.Cancelled) ||
            SwingAutomationPolicy.India(entry.CreatedAt).Date != date)
            return StopAction.Hold;

        var reference = ProtectionReference(intent);
        var stop = account.Orders.SingleOrDefault(o => o.Reference == reference);
        // A second order may be a manual exit or a replacement position even if the net units match.
        if (account.Orders.Any(o => Matches(o) && o != entry && o != stop &&
                (o.CreatedAt >= entry.CreatedAt || o.State is not
                    (OrderState.Cancelled or OrderState.RejectedByBroker or OrderState.Filled))))
            return StopAction.Hold;
        var positions = account.Positions.Where(p => p.Symbol == contract.TradingSymbol &&
            p.Exchange == contract.Exchange && p.Quantity != 0).ToArray();
        var held = positions is [{ Product: "NRML" } p] && p.Quantity == quantity;
        if (stop == null)
        {
            // Never infer absence from an empty reference lookup alone, or retry an uncertain repair.
            return lookup == null && held && intent.Status != "ProtectionRecoverySubmitting" &&
                SwingAutomationPolicy.ExchangeOpen(now) ? StopAction.Restore : StopAction.Hold;
        }
        if (!Matches(stop) || stop.Product != "NRML" || stop.Direction != Direction.Sell ||
            stop.Quantity != quantity || stop.Trigger != intent.StopLoss || stop.CreatedAt < entry.CreatedAt ||
            string.IsNullOrWhiteSpace(stop.Id) || lookup != null &&
            (lookup.ClientReference != reference || lookup.BrokerOrderId != stop.Id ||
             lookup.FilledQuantity != stop.Filled || lookup.State != stop.State))
            return StopAction.Hold;
        if (stop.State == OrderState.Filled && stop.Filled == quantity && positions.Length == 0 &&
            IsConfirmedFinalFill(lookup, quantity))
            return StopAction.Closed;
        return held && stop.State == OrderState.BrokerAcknowledged && stop.Filled == 0
            ? StopAction.Confirm : StopAction.Hold;
    }

    private async Task RecoverGrowwStopAsync(TradingDbContext db, LiveExecutionIntent intent, CancellationToken token)
    {
        var reference = ProtectionReference(intent);
        var contract = await db.Instruments.AsNoTracking().SingleAsync(i => i.Id == intent.InstrumentId, token);
        if (await OwnIntents(db).AnyAsync(i => i.InstrumentId == intent.InstrumentId && i.Id != intent.Id &&
                i.Status != "Closed" && i.Status != "Rejected" && i.Status != "Pending", token))
        {
            await HoldStopRecoveryAsync(db, intent, token);
            return;
        }

        var lookup = await broker.GetOrderAsync(reference, token);
        var account = await broker.ReadAccountAsync(token);
        var action = AssessInitialStop(intent, contract, account, lookup, timeProvider.GetUtcNow());
        if (action == StopAction.Hold)
        {
            await HoldStopRecoveryAsync(db, intent, token);
            return;
        }
        if (action == StopAction.Closed)
        {
            intent.Protected(lookup!.BrokerOrderId, timeProvider.GetUtcNow());
            intent.Closed(timeProvider.GetUtcNow());
            await db.SaveChangesAsync(token);
            await TryRecordLiveEventAsync(db, intent, "BrokerStopFilledBeforePaperExit",
                new { lookup.BrokerOrderId, lookup.FilledQuantity, lookup.AverageFillPrice, lookup.PricedQuantity, lookup.UpdatedAtUtc }, token);
            return;
        }

        BrokerProtectionSnapshot verifiedStop;
        if (action == StopAction.Restore)
        {
            // Claim exactly one attempt using the existing optimistic concurrency token.
            // Groww checks the same client reference again in SubmitAsync before any POST.
            intent.ReserveInitialStopRecovery();
            await db.SaveChangesAsync(token);
            if (timeProvider.GetUtcNow() - account.ObservedAt > TimeSpan.FromSeconds(5) ||
                !SwingAutomationPolicy.ExchangeOpen(timeProvider.GetUtcNow()))
                throw new BrokerOrderOutcomeUnknownException(reference);
            verifiedStop = await broker.CreateProtectionAsync(new(reference, contract.Id, contract.TradingSymbol,
                contract.Exchange, intent.FilledQuantity, intent.StopLoss), token);
        }
        else
        {
            var id = account.Orders.Single(o => o.Reference == reference).Id;
            verifiedStop = await broker.ConfirmProtectionAsync(id, intent.FilledQuantity, intent.StopLoss, token);
            if (verifiedStop.BrokerProtectionId != id)
                throw new BrokerOrderOutcomeUnknownException(reference);
        }
        if (string.IsNullOrWhiteSpace(verifiedStop.BrokerProtectionId) || verifiedStop.Quantity != intent.FilledQuantity ||
            verifiedStop.StopLoss != intent.StopLoss || verifiedStop.Status is not ("TRIGGER_PENDING" or "OPEN"))
            throw new BrokerOrderOutcomeUnknownException(reference);

        var entry = await broker.GetOrderAsync(intent.ClientReference, token);
        intent.Protected(verifiedStop.BrokerProtectionId, timeProvider.GetUtcNow());
        if (intent.FilledQuantity != intent.Quantity)
            intent.FlagParityMismatch("Broker entry only partially filled; paper quantity differs from live exposure.");
        else if (entry == null || entry.BrokerOrderId != intent.BrokerOrderId || entry.FilledQuantity != intent.FilledQuantity ||
                 entry.AverageFillPrice == null || entry.AverageFillPrice != intent.AverageFillPrice)
            intent.FlagParityMismatch("Broker fill price is unavailable or inconsistent; protected exposure needs reconciliation.");
        await db.SaveChangesAsync(token);
        await TryRecordLiveEventAsync(db, intent, "RecoveredProtection", new { verifiedStop, restored = action == StopAction.Restore }, token);
        wakeSignal.Notify();
    }

    private async Task HoldStopRecoveryAsync(TradingDbContext db, LiveExecutionIntent intent, CancellationToken token)
    {
        const string reason = "Stop not verified. Check Groww immediately; new entries blocked pending reconciliation.";
        if (intent.Status is "FilledUnprotected" or "PartiallyFilled") intent.BeginProtection();
        if (intent.LastError == reason && !db.ChangeTracker.HasChanges()) return;
        intent.RecordExitUncertainty(reason);
        await db.SaveChangesAsync(token);
        await TryRecordLiveEventAsync(db, intent, "ProtectionRecoveryPending", new { reason }, token);
    }
}
