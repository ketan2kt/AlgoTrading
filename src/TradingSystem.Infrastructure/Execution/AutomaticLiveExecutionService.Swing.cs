using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomaticLiveExecutionService
{
    internal static string ProtectionReference(LiveExecutionIntent intent) => intent.RenewedProtectionReference ?? Reference("LP", intent.Id);
    internal static bool SwingProtectionNeedsRenewal(LiveExecutionIntent intent, DateTimeOffset now) =>
        intent.IsSwing && intent.ProtectedAtUtc is { } protectedAt &&
        SwingAutomationPolicy.India(protectedAt).Date < SwingAutomationPolicy.India(now).Date &&
        SwingAutomationPolicy.ExchangeOpen(now) && intent.FilledQuantity > 0 &&
        intent.Status is "Protected" or "FinalExitPending" or "FinalSellSubmitting";

    private async Task RenewSwingProtectionAsync(TradingDbContext db, CancellationToken token)
    {
        if (!SwingAutomationPolicy.ExchangeOpen(timeProvider.GetUtcNow())) return;
        await db.Database.OpenConnectionAsync(token);
        await using var mutex = db.Database.GetDbConnection().CreateCommand();
        mutex.CommandText = "SELECT pg_try_advisory_lock(@key)";
        var key = mutex.CreateParameter(); key.ParameterName = "key";
        key.Value = BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("swing-protection:" + broker.Broker + ":" + broker.Account)), 0);
        mutex.Parameters.Add(key);
        if (await mutex.ExecuteScalarAsync(token) is not true) return;
        try { await RenewSwingProtectionCoreAsync(db, token); }
        finally
        {
            mutex.CommandText = "SELECT pg_advisory_unlock(@key)";
            if (db.Database.GetDbConnection().State == System.Data.ConnectionState.Open) await mutex.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    internal async Task RenewSwingProtectionCoreAsync(TradingDbContext db, CancellationToken token)
    {
        var now = timeProvider.GetUtcNow();
        if (!SwingAutomationPolicy.ExchangeOpen(now)) return;
        var intents = await OwnIntents(db).Where(x => x.IsSwing && x.FilledQuantity > 0 &&
            (x.Status == "Protected" || x.Status == "FinalExitPending" || x.Status == "FinalSellSubmitting" ||
             x.Status == "SwingExitReady" || x.Status == "SwingExitSubmitting")).ToArrayAsync(token);
        foreach (var intent in intents)
        {
            // A DAY stop cannot be reused under yesterday's client reference. Verify account,
            // quantity and absence of a competing working sell before reserving a new reference.
            var instrument = await db.Instruments.AsNoTracking().SingleAsync(x => x.Id == intent.InstrumentId, token);
            if (intent.Status is "SwingExitReady" or "SwingExitSubmitting")
            { await ContinueSwingGapExitAsync(db, intent, instrument, token); continue; }
            var source = await db.MarketPaperPositions.AsNoTracking().SingleAsync(x => x.Id == intent.SourceId, token);
            var exitRequested = source.Status != "Active" || await SwingAutomationService.ExitRequestedAsync(db, intent, token);
            if (!SwingProtectionNeedsRenewal(intent, now))
            {
                if (exitRequested || intent.Status == "FinalExitPending")
                    await PrepareSwingExitAsync(db, intent, instrument, token);
                continue;
            }
            var account = await broker.ReadAccountAsync(token);
            now = timeProvider.GetUtcNow();
            if (account.ObservedAt > now || now - account.ObservedAt > TimeSpan.FromSeconds(30)) continue;
            var owners = await OwnIntents(db).CountAsync(x => x.InstrumentId == intent.InstrumentId && x.Status != "Closed" && x.Status != "Rejected", token);
            var held = account.Positions.Where(x => x.Symbol == instrument.TradingSymbol && x.Exchange == instrument.Exchange && x.Product == "NRML").Sum(x => x.Quantity);
            var exitReference = Reference("LX", intent.SourceId);
            var activeSell = account.Orders.Any(x => x.Symbol == instrument.TradingSymbol && x.Exchange == instrument.Exchange &&
                x.Product == "NRML" && x.Direction == Direction.Sell && x.Reference != exitReference &&
                x.State is not (OrderState.Cancelled or OrderState.RejectedByBroker or OrderState.Filled));
            if (owners != 1 || held != intent.FilledQuantity || activeSell || intent.ExternalReconciliationPending)
            {
                intent.RecordExitUncertainty("Swing overnight exposure/competing orders need reconciliation before protection renewal.");
                await db.SaveChangesAsync(token); continue;
            }
            var oldStop = await broker.GetOrderAsync(ProtectionReference(intent), token);
            if (oldStop is not null && (oldStop.FilledQuantity != 0 || oldStop.State is not (OrderState.Cancelled or OrderState.RejectedByBroker)))
            {
                intent.RecordExitUncertainty("Yesterday's DAY stop has an unresolved outcome; no duplicate protection submitted.");
                await db.SaveChangesAsync(token); continue;
            }
            using var scope = scopeFactory.CreateScope();
            var quote = await PaperMarketDataGateway.Resolve(scope.ServiceProvider).GetQuoteAsync(new(instrument.Exchange, "FNO", instrument.TradingSymbol), token);
            now = timeProvider.GetUtcNow();
            if (!LiveEntryQuoteVerifier.Evaluate(quote, now).Allowed || !SwingAutomationPolicy.ExchangeOpen(now)) continue;
            if ((quote.BidPrice <= intent.StopLoss || exitRequested || intent.Status == "FinalExitPending") && intent.Status != "FinalSellSubmitting")
            {
                intent.BeginSwingExit(); await db.SaveChangesAsync(token);
                await ContinueSwingGapExitAsync(db, intent, instrument, token); continue;
            }
            if (intent.Status == "FinalSellSubmitting") continue; // pre-existing unknown order remains read-only
            intent.ReserveSwingProtection(Reference("LP", Guid.NewGuid()));
            await db.SaveChangesAsync(token); // never repeat an uncertain protection write after restart
            var protection = await broker.CreateProtectionAsync(new(ProtectionReference(intent), instrument.Id, instrument.TradingSymbol,
                instrument.Exchange, intent.FilledQuantity, intent.StopLoss), token);
            intent.Protected(protection.BrokerProtectionId, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(token);
            await TryRecordLiveEventAsync(db, intent, "SwingDayProtectionRenewed", new { protection, reference = ProtectionReference(intent) }, token);
        }
    }

    private async Task ContinueSwingGapExitAsync(TradingDbContext db, LiveExecutionIntent intent, Instrument instrument, CancellationToken token)
    {
        if (!SwingAutomationPolicy.ExchangeOpen(timeProvider.GetUtcNow())) return;
        BrokerOrderSnapshot? order;
        if (intent.Status == "SwingExitSubmitting")
        {
            order = await broker.GetOrderAsync(intent.SwingExitReference!, token);
            if (order is null)
            { intent.RecordExitUncertainty("Swing sell outcome unknown; recovering the same reference, no duplicate submission."); await db.SaveChangesAsync(token); return; }
            order = await SettleActionAsync(order, intent.SwingExitReference!, intent.FilledQuantity, token);
        }
        else
        {
            var account = await broker.ReadAccountAsync(token);
            var now = timeProvider.GetUtcNow();
            var held = account.Positions.Where(x => x.Symbol == instrument.TradingSymbol && x.Exchange == instrument.Exchange && x.Product == "NRML").Sum(x => x.Quantity);
            if (account.ObservedAt > now || now - account.ObservedAt > TimeSpan.FromSeconds(30) || held != intent.FilledQuantity ||
                account.Orders.Any(x => x.Symbol == instrument.TradingSymbol && x.Exchange == instrument.Exchange && x.Product == "NRML" &&
                    x.Direction == Direction.Sell && x.State is not (OrderState.Filled or OrderState.Cancelled or OrderState.RejectedByBroker)))
            { intent.RecordExitUncertainty("Swing exit waits for verified account quantity and no competing sell."); await db.SaveChangesAsync(token); return; }
            using var scope = scopeFactory.CreateScope();
            var quote = await PaperMarketDataGateway.Resolve(scope.ServiceProvider).GetQuoteAsync(new(instrument.Exchange, "FNO", instrument.TradingSymbol), token);
            now = timeProvider.GetUtcNow();
            if (!LiveEntryQuoteVerifier.Evaluate(quote, now).Allowed || !SwingAutomationPolicy.ExchangeOpen(now)) return;
            intent.ReserveSwingExit(Reference("SX", Guid.NewGuid()));
            await db.SaveChangesAsync(token);
            order = await SubmitPaperActionAsync(intent, instrument, Direction.Sell, intent.FilledQuantity, quote.BidPrice!.Value, intent.SwingExitReference!, token);
        }
        if (order.State is not (OrderState.Filled or OrderState.Cancelled or OrderState.RejectedByBroker) || order.FilledQuantity > intent.FilledQuantity)
            throw new BrokerOrderOutcomeUnknownException(intent.SwingExitReference!);
        var remaining = intent.FilledQuantity - order.FilledQuantity;
        if (await AvailableManagedQuantityAsync(db, intent, token) != remaining)
        { intent.RecordExitUncertainty("Swing sell fill/exposure mismatch; no new sell until reconciled."); await db.SaveChangesAsync(token); return; }
        intent.SettleSwingExit(order.FilledQuantity, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(token);
        await TryRecordLiveEventAsync(db, intent, "SwingOpeningGapExit", new { order, remaining }, token);
    }

    private async Task PrepareSwingExitAsync(TradingDbContext db, LiveExecutionIntent intent, Instrument instrument, CancellationToken token)
    {
        var reference = ProtectionReference(intent);
        var stop = await broker.GetOrderAsync(reference, token);
        if (IsConfirmedFinalFill(stop, intent.FilledQuantity) && stop!.BrokerOrderId == intent.ProtectionId)
        {
            intent.Closed(timeProvider.GetUtcNow()); await db.SaveChangesAsync(token);
            await TryRecordLiveEventAsync(db, intent, "BrokerStopFilled", new { stop }, token); return;
        }
        if (stop is null || stop.BrokerOrderId != intent.ProtectionId || stop.FilledQuantity != 0)
        { intent.RecordExitUncertainty("Swing stop identity/fill is uncertain; no competing sell submitted."); await db.SaveChangesAsync(token); return; }
        if (intent.Status == "Protected") { intent.BeginFinalExit(); await db.SaveChangesAsync(token); }
        if (stop.State == OrderState.BrokerAcknowledged)
        {
            await broker.CancelAsync(reference, token);
            stop = await broker.GetOrderAsync(reference, token);
        }
        if (stop is not { FilledQuantity: 0, State: OrderState.Cancelled or OrderState.RejectedByBroker } ||
            await AvailableManagedQuantityAsync(db, intent, token) != intent.FilledQuantity)
        {
            intent.RecordExitUncertainty("Swing stop cancellation or exposure is not confirmed; no duplicate exit.");
            await db.SaveChangesAsync(token); return;
        }
        intent.BeginSwingExit(); await db.SaveChangesAsync(token);
        await ContinueSwingGapExitAsync(db, intent, instrument, token);
    }
}
