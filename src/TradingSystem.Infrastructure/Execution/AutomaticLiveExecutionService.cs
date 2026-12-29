using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Risk;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomaticLiveExecutionService(
    IServiceScopeFactory scopeFactory,
    ILiveExecutionBrokerGateway broker,
    LiveExecutionWakeSignal wakeSignal,
    IOptions<LiveExecutionOptions> options,
    TimeProvider timeProvider,
    ILogger<AutomaticLiveExecutionService> logger) : BackgroundService
{
    internal const string ControlledTestKey = "LiveControlledBrokerTestCompleted";

    private IQueryable<LiveExecutionIntent> OwnIntents(TradingDbContext db) =>
        db.LiveExecutionIntents.Where(x => x.ExecutionBroker == broker.Broker && x.ExecutionAccount == broker.Account);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.BuildEnabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunCycleAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                using var failureScope = scopeFactory.CreateScope();
                failureScope.ServiceProvider.GetService<LiveEntryReadiness>()?.BlockBroker(broker.Broker,
                    "Broker verification or execution cycle failed; reconciliation is required before new orders.", timeProvider.GetUtcNow());
                LogCycleFailed(logger, exception);
            }
            await wakeSignal.WaitAsync(TimeSpan.FromSeconds(options.Value.PollIntervalSeconds),
                stoppingToken, broker.Broker);
        }
    }

    internal async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        // Already-sent buys are exposure, not admission requests. A disconnected
        // arm service or an unrelated reconciliation hold must not strand a fill.
        // No recovery, stop rollover or external exit is possible without a
        // managed order. Read the authoritative ledger each cycle (no TTL).
        var hasWork = (await EntryLedger.ReadAsync(db, """
            SELECT EXISTS(SELECT 1 FROM trading.live_execution_intents
             WHERE "ExecutionBroker" = $1 AND "ExecutionAccount" = $2
               AND ("Status" NOT IN ('Closed','Rejected') OR "ExternalReconciliationPending"))
            """, r => r.GetBoolean(0), cancellationToken, broker.Broker, broker.Account)).Single();
        var recoveredEntry = hasWork && await RecoverSubmittedEntryAsync(db, cancellationToken);
        var armService = scope.ServiceProvider.GetRequiredService<ILiveTradingArmService>();
        var arm = await armService.GetRoutingAsync(cancellationToken);
        arm = arm with { Markets = arm.Markets.Where(x => x.ExecutionBroker == broker.Broker).ToArray() };
        foreach (var market in arm.Markets.Where(x => x.Armed))
        {
            var readiness = scope.ServiceProvider.GetService<LiveEntryReadiness>();
            if (readiness?.Read(market.Market, broker.Broker, timeProvider.GetUtcNow()).Status == "Unknown")
                readiness.Report(market.Market, broker.Broker, "Unknown", "Checking broker readiness and managed exposure.", timeProvider.GetUtcNow());
        }
        if (broker.Broker == "Upstox" && !arm.Markets.Any(x => x.Armed) && !hasWork) return;

        // Disarming prevents new entries, not the management of positions already
        // opened while armed. Paper exits and protection changes still have to flow.
        if (hasWork)
        {
            await RenewSwingProtectionAsync(db, cancellationToken);
            await ReconcileExternalExitsAsync(db, cancellationToken);
            await ReconcileAsync(db, cancellationToken);
            await SyncProtectedPositionsAsync(db, cancellationToken);
        }
        // Always reconcile live exposure and re-read blockers before entry,
        // including when another worker created an intent after the first read.
        foreach (var marketArm in arm.Markets.Where(value => value.Armed && value.ChangedAtUtc is not null))
            await AuditMissedClosedPositionsAsync(db, marketArm.Market.ToLowerInvariant(),
                marketArm.ChangedAtUtc!.Value, cancellationToken);
        bool reconciled;
        var emptyLedger = false;
        try
        {
            // Re-read ALL accounts after the broker reply. With no exposure,
            // unresolved work or pending intent anywhere, there cannot be any
            // blockers to materialise or previous orders to resume. Never infer
            // this from the first observation, or carry it into the next cycle.
            var positions = hasWork ? null : await broker.GetPositionsAsync(cancellationToken);
            emptyLedger = positions is { Count: 0 } &&
                (await EntryLedger.ReadAsync(db, """
                    SELECT NOT EXISTS(SELECT 1 FROM trading.live_execution_intents
                    WHERE "Status" NOT IN ('Closed','Rejected') OR "ExternalReconciliationPending")
                    """, r => r.GetBoolean(0), cancellationToken)).Single();
            reconciled = emptyLedger
                ? ReconcileManagedPositions([], positions!, timeProvider.GetUtcNow()).TradingPermitted
                : await ReconcileAsync(db, cancellationToken, positions);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            await NoteDeferredEntriesAsync(db, arm, "Live discovery deferred: reconciliation could not complete.", cancellationToken);
            throw;
        }
        if (!reconciled)
        {
            await NoteDeferredEntriesAsync(db, arm, "Live discovery deferred: broker exposure did not reconcile.", cancellationToken);
            return;
        }

        if (emptyLedger)
        {
            if (!arm.Markets.Any(m => m.Armed && m.ChangedAtUtc != null)) return;
            ReportEntryReadiness(arm, "Monitoring", "Waiting for a valid setup; fresh Groww or Upstox data is accepted. Broker and risk checks still apply.");
            await DiscoverEntriesAsync(db, armService, arm, cancellationToken);
            return;
        }

        var blockers = await OwnIntents(db).Where(value =>
                value.Status == "SwingExitReady" || value.Status == "SwingExitSubmitting" ||
                value.Status == "FinalExitPending" || value.Status == "FinalSellSubmitting" ||
                value.Status == "ResidualStopSubmitting" || value.Status == "ResidualProtected" ||
                value.Status == "PartialProtectionResizing" || value.Status == "PartialSubmitting" || value.Status == "AddOnSubmitting" || value.Status == "ProtectedScaleMismatch" ||
                value.Status == "ReconciliationRequired" || value.Status == "EntrySubmitting" ||
                value.Status == "ProtectionSubmitting" || value.Status == "ProtectionRecoverySubmitting" ||
                value.ExternalReconciliationPending || (value.Status == "Protected" && value.LastError != null))
            .ToListAsync(cancellationToken);
        foreach (var stale in blockers.Where(IsDefinitivePreSubmissionRejection))
            stale.Reject(stale.LastError!, timeProvider.GetUtcNow());
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(cancellationToken);
        if (blockers.Any(value => value.Status is "SwingExitReady" or "SwingExitSubmitting" or "FinalExitPending" or "FinalSellSubmitting" or "ResidualStopSubmitting" or
                                  "ResidualProtected" or "PartialProtectionResizing" or "PartialSubmitting" or "AddOnSubmitting" or "ProtectedScaleMismatch" or
                                  "ReconciliationRequired" or "EntrySubmitting" or "ProtectionSubmitting" or "ProtectionRecoverySubmitting" ||
                                  value.Status == "Protected" && value.LastError is not null))
        {
            await NoteDeferredEntriesAsync(db, arm, "Live discovery deferred: an unresolved managed order blocked new entries.", cancellationToken);
            return;
        }
        if (recoveredEntry || await OwnIntents(db).AnyAsync(value =>
                value.Status == "Submitted" || value.Status == "PartiallyFilled" ||
                value.Status == "FilledUnprotected" || value.ExternalReconciliationPending, cancellationToken))
            return;
        var armedMarkets = arm.Markets.Where(value => value.Armed && value.ChangedAtUtc is not null)
            .Select(value => value.Market).ToArray();
        if (armedMarkets.Length == 0) return;
        // Account-specific management above stays independent, but switching brokers
        // must not bypass the existing unresolved-exposure block on NEW entries.
        if (await db.LiveExecutionIntents.AsNoTracking().AnyAsync(value =>
                (value.ExecutionBroker != broker.Broker || value.ExecutionAccount != broker.Account) &&
                value.Status != "Closed" && value.Status != "Rejected" &&
                ((value.Status != "Protected" && value.Status != "Pending") ||
                 value.ExternalReconciliationPending || value.LastError != null ||
                 value.ExecutionBroker == broker.Broker), cancellationToken))
        {
            await NoteDeferredEntriesAsync(db, arm,
                "Live discovery deferred: another execution account has unresolved managed exposure.", cancellationToken);
            return;
        }
        ReportEntryReadiness(arm, "Monitoring", "Waiting for a valid setup; fresh Groww or Upstox data is accepted. Broker and risk checks still apply.");
        var pending = await OwnIntents(db).Where(value =>
            value.Status == "Pending" && armedMarkets.Contains(value.Market))
            .OrderBy(value => value.CreatedAtUtc).ToListAsync(cancellationToken);
        var recoverable = pending.FirstOrDefault(value =>
            arm.ForMarket(value.Market)?.ChangedAtUtc <= value.CreatedAtUtc);
        if (recoverable is not null)
        {
            var current = await armService.GetRoutingAsync(cancellationToken);
            if (current.ForMarket(recoverable.Market) is { Armed: true } route && route.ExecutionBroker == broker.Broker)
                await SubmitEntryAsync(db, recoverable, cancellationToken);
            else await NoteEntryAsync(recoverable.Market.ToLowerInvariant(), recoverable.SourceId, recoverable.InstrumentId,
                "Live switch was OFF at the pre-submission recheck.", cancellationToken);
            return;
        }

        await DiscoverEntriesAsync(db, armService, arm, cancellationToken);
    }

    private async Task DiscoverEntriesAsync(TradingDbContext db, ILiveTradingArmService armService,
        LiveTradingArmStatus arm, CancellationToken cancellationToken)
    {
        // A Hero Zero pair is persisted together. Process multiple eligible paper
        // legs in the same cycle rather than imposing a polling interval per leg.
        for (var entryIndex = 0; entryIndex < 8; entryIndex++)
        {
            LiveExecutionIntent? intent = null;
            foreach (var marketArm in arm.Markets.Where(value => value.Armed && value.ChangedAtUtc is not null))
            {
                intent = await DiscoverMarketPositionAsync(db, marketArm.Market.ToLowerInvariant(),
                    marketArm.ChangedAtUtc!.Value, cancellationToken);
                if (intent is null && marketArm.Market == "NIFTY")
                    intent = await DiscoverNiftyAsync(db, marketArm.ChangedAtUtc.Value, cancellationToken);
                if (intent is null)
                    intent = await DiscoverMarketPositionAsync(db, marketArm.Market.ToLowerInvariant(),
                        marketArm.ChangedAtUtc.Value, cancellationToken, swing: true);
                if (intent is not null) break;
            }
            if (intent is null)
            {
                await NoteExpiredEntriesAsync(db,arm,cancellationToken);
                return;
            }
            db.LiveExecutionIntents.Add(intent);
            await db.SaveChangesAsync(cancellationToken); // durable idempotency boundary before broker I/O
            var current = await armService.GetRoutingAsync(cancellationToken);
            if (current.ForMarket(intent.Market) is not { Armed: true } route || route.ExecutionBroker != broker.Broker)
            {
                await NoteEntryAsync(intent.Market.ToLowerInvariant(), intent.SourceId, intent.InstrumentId,
                    "Live switch was OFF at the pre-submission recheck.", cancellationToken);
                return;
            }
            await SubmitEntryAsync(db, intent, cancellationToken);
            if (intent.Status != "Protected" || intent.LastError is not null ||
                !await ReconcileAsync(db, cancellationToken)) return;
        }
    }

    private async Task AuditMissedClosedPositionsAsync(TradingDbContext db,
        string market, DateTimeOffset armedAtUtc, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().AddSeconds(-options.Value.SignalMaximumAgeSeconds);
        var closed = await EntryLedger.ReadAsync(db, """
            SELECT "Id", "Market", "Strategy", "StopLoss", "UnderlyingInstrumentId", "OpenedAtUtc", "ClosedAtUtc"
            FROM trading.market_paper_positions WHERE "Market" = $1 AND "Status" <> 'Active'
              AND "OpenedAtUtc" >= $2 AND "ClosedAtUtc" >= $3 ORDER BY "ClosedAtUtc" DESC LIMIT 50
            """, r => new { Id = r.GetGuid(0), Market = r.GetString(1), Strategy = r.GetString(2),
                StopLoss = r.GetDecimal(3), UnderlyingInstrumentId = r.GetGuid(4),
                OpenedAtUtc = r.GetFieldValue<DateTimeOffset>(5), ClosedAtUtc = r.GetFieldValue<DateTimeOffset>(6) },
            cancellationToken, market, armedAtUtc, cutoff);
        foreach (var source in closed)
        {
            if (!IsLiveBrokerProtectable(source.Strategy, source.StopLoss)) continue;
            if (await db.LiveExecutionIntents.AsNoTracking().AnyAsync(value =>
                    value.SourceType == "MARKET_POSITION" && value.SourceId == source.Id,
                    cancellationToken)) continue;
            var outcome = $"LiveParityMissed:{source.Id:N}";
            if (await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                    value.Market == source.Market && value.Outcome == outcome,
                    cancellationToken)) continue;
            db.MarketStrategyAudits.Add(new MarketStrategyAudit(Guid.NewGuid(), source.Market,
                source.UnderlyingInstrumentId, timeProvider.GetUtcNow(), outcome, 0m,
                JsonSerializer.Serialize(new
                {
                    sourcePositionId = source.Id, source.OpenedAtUtc, source.ClosedAtUtc,
                    reason = "Paper position closed before live discovery; no stale live entry was submitted."
                })));
        }
        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(cancellationToken);
    }

    // New, pending and already submitted orders must settle paired failures identically.
    private async Task SubmitEntryAsync(TradingDbContext db,
        LiveExecutionIntent intent, CancellationToken cancellationToken)
    {
        try
        {
            await SubmitAndProtectAsync(db, intent, cancellationToken);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or DbUpdateException))
        {
            if (intent.Status == "Rejected")
                await CompensateEntryAsync(db, intent, cancellationToken);
            else
                await QuarantineUncertainPairAsync(db, intent, cancellationToken);
            throw;
        }
        if (intent.Status == "Rejected" || intent is { Status: "Protected", LastError: not null })
            await CompensateEntryAsync(db, intent, cancellationToken);
    }

    private async Task CompensateEntryAsync(TradingDbContext db, LiveExecutionIntent intent, CancellationToken token)
    {
        if (intent.SourceType != "MARKET_POSITION" || intent.IsSwing) return;
        var source = await db.MarketPaperPositions.AsNoTracking().SingleAsync(p => p.Id == intent.SourceId, token);
        if (!TryOtherPairedLeg(source.Strategy, out var counterpart)) return;
        var exits = await ReservePairExitsAsync(db, intent, source, counterpart, token,
            submissionMismatch: intent.Status == "Protected" && intent.LastError is not null);
        foreach (var (leg, price) in exits)
            await MirrorFinalExitAsync(db, leg, price, token);
    }

    private async Task QuarantineUncertainPairAsync(TradingDbContext db,
        LiveExecutionIntent uncertain, CancellationToken cancellationToken)
    {
        if (uncertain.SourceType != "MARKET_POSITION") return;
        var source = await db.MarketPaperPositions.AsNoTracking().SingleAsync(value =>
            value.Id == uncertain.SourceId, cancellationToken);
        if (!TryOtherPairedLeg(source.Strategy, out var otherStrategy)) return;
        var otherId = await db.MarketPaperPositions.AsNoTracking().Where(value =>
                value.Market == source.Market && value.Strategy == otherStrategy &&
                value.OpenedAtUtc == source.OpenedAtUtc)
            .Select(value => value.Id).FirstOrDefaultAsync(cancellationToken);
        if (otherId == Guid.Empty) return;
        var openLeg = await OwnIntents(db).SingleOrDefaultAsync(value =>
            value.SourceType == "MARKET_POSITION" && value.SourceId == otherId &&
            value.Status == "Protected", cancellationToken);
        if (openLeg is null) return;
        openLeg.RequireReconciliation("Paired counterpart has an uncertain broker outcome; reconcile both legs.");
        await db.SaveChangesAsync(cancellationToken);
    }

    // Persist both exit reservations in one commit before the first broker operation.
    // A crash after the rejection/partial fill but before this commit is repaired by sync.
    private async Task<List<(LiveExecutionIntent Leg, decimal Price)>> ReservePairExitsAsync(
        TradingDbContext db, LiveExecutionIntent intent, MarketPaperPosition source,
        string otherStrategy, CancellationToken token, bool submissionMismatch = false)
    {
        var other = await (from p in db.MarketPaperPositions
                           join i in OwnIntents(db) on p.Id equals i.SourceId
                           where p.Market == source.Market && p.Strategy == otherStrategy &&
                               p.OpenedAtUtc == source.OpenedAtUtc && i.SourceType == "MARKET_POSITION" &&
                               i.Market == intent.Market && !i.IsSwing
                           select new { Intent = i, p.CurrentPrice }).SingleOrDefaultAsync(token);
        // After restart a warning alone is not evidence of an entry failure.
        // Never mistake a later manual or mirrored reduction for an initial short fill.
        static bool FailedEntry(LiveExecutionIntent leg) =>
            leg is { Status: "Rejected", FilledQuantity: 0 } ||
            leg is { Status: "Protected", ExternalExitQuantity: 0, MirroredPartialExitQuantity: 0,
                MirroredAddOnQuantity: 0, FilledQuantity: > 0 } && leg.FilledQuantity < leg.Quantity;

        List<(LiveExecutionIntent, decimal)> exits = [];
        if (intent.ExternalReconciliationPending || intent.HasProtectionWarning ||
            other?.Intent.ExternalReconciliationPending == true || other?.Intent.HasProtectionWarning == true ||
            !submissionMismatch && !FailedEntry(intent) && (other is null || !FailedEntry(other.Intent))) return exits;
        if (intent.Status == "Protected") exits.Add((intent, source.CurrentPrice));
        if (other?.Intent.Status == "Protected") exits.Add((other.Intent, other.CurrentPrice));
        foreach (var (leg, _) in exits) leg.BeginFinalExit();
        if (exits.Count != 0) await db.SaveChangesAsync(token);
        return exits;
    }

    private async Task SyncProtectedPositionsAsync(TradingDbContext db,
        CancellationToken cancellationToken)
    {
        var managed = await OwnIntents(db).Where(value => value.Status == "Protected" || value.Status == "ProtectedScaleMismatch" ||
            value.Status == "FinalExitPending" || value.Status == "FinalSellSubmitting" || value.Status == "ResidualStopSubmitting" ||
            value.Status == "ResidualProtected" || value.Status == "AddOnSubmitting" || value.Status == "PartialProtectionResizing" || value.Status == "PartialSubmitting")
            .OrderBy(value => value.CreatedAtUtc).ToListAsync(cancellationToken);
        foreach (var intent in managed)
        {
            if (intent.IsSwing) continue; // separate swing lifecycle owns stop rollover and exact-remaining exits
            try
            {
                if (intent.ExternalReconciliationPending || intent.HasProtectionWarning) continue;
                if (intent.Status == "PartialProtectionResizing")
                    await RestoreUnsentPartialProtectionAsync(db, intent, cancellationToken);
                else if (intent.Status is "ResidualStopSubmitting" or "ResidualProtected")
                {
                    var existing = await broker.GetOrderAsync(Reference("LR", intent.Id), cancellationToken)
                        ?? throw new BrokerOrderOutcomeUnknownException(Reference("LR", intent.Id));
                    if (IsConfirmedFinalFill(existing, intent.FilledQuantity))
                    {
                        intent.Closed(timeProvider.GetUtcNow());
                        await db.SaveChangesAsync(cancellationToken);
                        await TryRecordLiveEventAsync(db, intent, "BrokerStopFilled",
                            new { existing.BrokerOrderId, existing.FilledQuantity, existing.AverageFillPrice, existing.PricedQuantity, existing.UpdatedAtUtc }, cancellationToken);
                    }
                    else if (intent.Status == "ResidualStopSubmitting")
                        await VerifyResidualProtectionAsync(db, intent, existing.BrokerOrderId, cancellationToken);
                    else if (existing.State != OrderState.BrokerAcknowledged || existing.FilledQuantity != 0)
                        throw new BrokerOrderOutcomeUnknownException(existing.ClientReference);
                }
                else if (intent.SourceType == "MARKET_POSITION")
                    await SyncMarketPositionAsync(db, intent, cancellationToken);
                else if (intent.SourceType == "NIFTY")
                    await SyncNiftyPositionAsync(db, intent, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Do not retry an order with an uncertain broker outcome or open a new
                // position while the existing one needs operator reconciliation.
                const string issue = "Paper/live lifecycle update needs broker reconciliation.";
                if (intent.Status is "FinalExitPending" or "FinalSellSubmitting" or "ResidualStopSubmitting" or
                    "ResidualProtected" or "PartialProtectionResizing" or "PartialSubmitting" or "AddOnSubmitting")
                {
                    // A recovery attempt may have advanced the durable phase even
                    // when its error text is unchanged. Never skip that state write.
                    if (intent.LastError == issue && !db.ChangeTracker.HasChanges()) continue;
                    intent.RecordExitUncertainty(issue);
                }
                else intent.RequireReconciliation(issue);
                await db.SaveChangesAsync(cancellationToken);
                await TryRecordLiveEventAsync(db, intent, "ReconciliationRequired",
                    new { errorType = exception.GetType().Name }, cancellationToken);
                LogCycleFailed(logger, exception);
            }
        }
    }

    internal async Task RecoverSubmittedProtectionAsync(TradingDbContext db,
        CancellationToken cancellationToken)
    {
        var pending = await OwnIntents(db).Where(value =>
                value.Status == "ProtectionSubmitting" || value.Status == "ProtectionRecoverySubmitting" ||
                (value.ExecutionBroker == "Groww" && !value.IsSwing &&
                 (value.Status == "FilledUnprotected" || value.Status == "PartiallyFilled")))
            .ToListAsync(cancellationToken);
        foreach (var intent in pending)
        {
            try
            {
                if (intent.ExecutionBroker == "Groww" && !intent.IsSwing)
                {
                    await RecoverGrowwStopAsync(db, intent, cancellationToken);
                    continue;
                }
                var reference = ProtectionReference(intent);
                BrokerOrderSnapshot? stop = null;
                for (var attempt = 0; attempt < 10 && stop is null; attempt++)
                {
                    stop = await broker.GetOrderAsync(reference, cancellationToken);
                    if (stop is null)
                        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
                if (stop is null)
                    throw new BrokerOrderOutcomeUnknownException(reference);
                if (stop.State is not (OrderState.BrokerAcknowledged or OrderState.PartiallyFilled))
                    throw new InvalidOperationException("Broker stop is not open during restart recovery.");
                var verifiedStop = await broker.ConfirmProtectionAsync(stop.BrokerOrderId, intent.FilledQuantity,
                    intent.StopLoss, cancellationToken);
                intent.Protected(stop.BrokerOrderId, timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                await TryRecordLiveEventAsync(db, intent, "RecoveredProtection", new { verifiedStop }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DbUpdateException) { throw; }
            catch (Exception exception)
            {
                if (intent.ExecutionBroker == "Groww" && !intent.IsSwing)
                    await HoldStopRecoveryAsync(db, intent, cancellationToken);
                else
                    intent.RequireReconciliation("Broker protection needs operator reconciliation after restart.");
                await db.SaveChangesAsync(cancellationToken);
                LogCycleFailed(logger, exception);
            }
        }
    }

    private async Task<bool> RecoverSubmittedEntryAsync(TradingDbContext db, CancellationToken token)
    {
        // Groww intraday fills already journalled as filled use the stricter stop
        // recovery protocol below. Never retry a buy or a reserved stop here.
        var sent = await OwnIntents(db).Where(i => !i.ExternalReconciliationPending &&
                (i.Status == "EntrySubmitting" || i.Status == "Submitted" ||
                 ((i.ExecutionBroker != "Groww" || i.IsSwing) &&
                  (i.Status == "PartiallyFilled" || i.Status == "FilledUnprotected"))))
            .OrderByDescending(i => i.FilledQuantity).ThenBy(i => i.CreatedAtUtc).ToListAsync(token);
        List<LiveExecutionIntent> waiting = [];
        foreach (var intent in sent)
            await ResumeAsync(intent, firstPass: true);
        await RecoverSubmittedProtectionAsync(db, token);
        // A slow or missing acknowledgement must not spend the fill timeout
        // before another contract's already visible fill gets its stop.
        foreach (var intent in waiting)
            await ResumeAsync(intent, firstPass: false);
        return sent.Count != 0;

        async Task ResumeAsync(LiveExecutionIntent intent, bool firstPass)
        {
            try
            {
                var order = await broker.GetOrderAsync(intent.ClientReference, token);
                if (firstPass && (order is null || order.FilledQuantity == 0))
                {
                    waiting.Add(intent);
                    return;
                }
                for (var attempt = 0; attempt < 9 && order is null; attempt++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                    order = await broker.GetOrderAsync(intent.ClientReference, token);
                }
                if (order is null) throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                // Pair exits are handled by sync after external reconciliation.
                await SubmitAndProtectAsync(db, intent, token, order);
            }
            catch (DbUpdateException) { throw; }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                if (intent.Status is "EntrySubmitting" or "Submitted" or "PartiallyFilled" or "FilledUnprotected")
                {
                    intent.RequireReconciliation("Broker entry submission outcome is unknown after restart.");
                    await db.SaveChangesAsync(token);
                }
                if (intent.Status == "ReconciliationRequired")
                    await QuarantineUncertainPairAsync(db, intent, token);
                LogCycleFailed(logger, exception);
            }
        }
    }

    private async Task SyncMarketPositionAsync(TradingDbContext db,
        LiveExecutionIntent intent, CancellationToken cancellationToken)
    {
        var source = await db.MarketPaperPositions.AsNoTracking().SingleOrDefaultAsync(value =>
            value.Id == intent.SourceId, cancellationToken);
        if (source is null)
            throw new InvalidOperationException("The linked paper position is missing.");
        if (TryOtherPairedLeg(source.Strategy, out var counterpart))
        {
            if (intent.Status == "Protected")
                await ReservePairExitsAsync(db, intent, source, counterpart, cancellationToken);
            if (intent.Status is "FinalExitPending" or "FinalSellSubmitting")
            {
                await MirrorFinalExitAsync(db, intent, source.CurrentPrice, cancellationToken);
                return;
            }
        }
        if (source.Status != "Active" && intent.Status != "PartialSubmitting")
        {
            await MirrorFinalExitAsync(db, intent, source.CurrentPrice, cancellationToken);
            return;
        }
        if (source.RemainingQuantity > source.Quantity ||
            (source.Status == "Active" && source.RemainingQuantity <= 0))
            throw new InvalidOperationException("The paper position has invalid remaining quantity.");
        var unmirroredPartial = source.PartialExitQuantity - intent.MirroredPartialExitQuantity;
        if (intent.ExternalExitQuantity == 0 && intent.Status != "ProtectedScaleMismatch" && (unmirroredPartial < 0 || unmirroredPartial >= intent.FilledQuantity))
            throw new InvalidOperationException("The paper partial exit cannot be reconciled safely.");
        if (intent.ExternalExitQuantity == 0 && unmirroredPartial > 0 && intent.Status != "ProtectedScaleMismatch")
            await MirrorPartialExitAsync(db, intent, unmirroredPartial,
                source.PartialExitPrice ?? source.CurrentPrice, cancellationToken);
        if (intent.Status == "ReconciliationRequired" || intent.ExternalReconciliationPending) return;
        if (source.Status != "Active")
        {
            await MirrorFinalExitAsync(db, intent, source.CurrentPrice, cancellationToken);
            return;
        }
        await MirrorStopUpdateAsync(db, intent, source.StopLoss, cancellationToken);
    }

    private async Task SyncNiftyPositionAsync(TradingDbContext db,
        LiveExecutionIntent intent, CancellationToken cancellationToken)
    {
        var prefix = intent.SourceId.ToString("N");
        var exit = await ReadPaperActionAsync(db, prefix + "-EXIT", cancellationToken);
        if (exit.Quantity > 0 && intent.Status is not ("AddOnSubmitting" or "PartialSubmitting"))
        {
            await MirrorFinalExitAsync(db, intent, exit.Price, cancellationToken);
            return;
        }
        var partial = await ReadPaperActionAsync(db, prefix + "-PARTIAL", cancellationToken);
        var addOn = await ReadPaperActionAsync(db, prefix + "-ADDON", cancellationToken);
        var unmirroredAddOn = addOn.Quantity - intent.MirroredAddOnQuantity;
        if (unmirroredAddOn < 0)
            throw new InvalidOperationException("The paper add-on cannot be reconciled safely.");
        if (intent.ExternalExitQuantity == 0 && unmirroredAddOn > 0 &&
            (intent.Status == "AddOnSubmitting" || intent.Status == "Protected" && partial.Quantity == 0))
            await MirrorAddOnAsync(db, intent, unmirroredAddOn, addOn.Price,
                cancellationToken);
        if (intent.ExternalReconciliationPending) return;
        exit = await ReadPaperActionAsync(db, prefix + "-EXIT", cancellationToken);
        if (exit.Quantity > 0 && intent.Status != "PartialSubmitting")
        {
            await MirrorFinalExitAsync(db, intent, exit.Price, cancellationToken);
            return;
        }
        partial = await ReadPaperActionAsync(db, prefix + "-PARTIAL", cancellationToken);
        var unmirroredPartial = partial.Quantity - intent.MirroredPartialExitQuantity;
        if (intent.ExternalExitQuantity == 0 && intent.Status != "ProtectedScaleMismatch" && (unmirroredPartial < 0 || unmirroredPartial >= intent.FilledQuantity))
            throw new InvalidOperationException("The paper partial exit cannot be reconciled safely.");
        if (intent.ExternalExitQuantity == 0 && unmirroredPartial > 0 && intent.Status != "ProtectedScaleMismatch")
            await MirrorPartialExitAsync(db, intent, unmirroredPartial, partial.Price,
                cancellationToken);
        if (intent.Status == "ReconciliationRequired" || intent.ExternalReconciliationPending) return;
        exit = await ReadPaperActionAsync(db, prefix + "-EXIT", cancellationToken);
        if (exit.Quantity > 0)
        {
            await MirrorFinalExitAsync(db, intent, exit.Price, cancellationToken);
            return;
        }
        var stopJson = await NiftyProtectionHistory.Latest(db, intent.SourceId)
            .FirstOrDefaultAsync(cancellationToken);
        if (TryReadDesiredStop(stopJson, out var paperStop))
            await MirrorStopUpdateAsync(db, intent, paperStop, cancellationToken);
    }

    private static async Task<PaperAction> ReadPaperActionAsync(TradingDbContext db,
        string clientReference, CancellationToken cancellationToken)
    {
        var json = await db.PaperBrokerEvents.AsNoTracking().Where(value =>
                value.ClientReference == clientReference && value.EventType == "OrderFilled")
            .OrderByDescending(value => value.Sequence).Select(value => value.PayloadJson)
            .FirstOrDefaultAsync(cancellationToken);
        return TryReadPaperAction(json, out var action) ? action : default;
    }

    internal static bool TryReadPaperAction(string? json, out PaperAction action)
    {
        action = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("cumulativeFilledQuantity", out var quantityNode) ||
                !quantityNode.TryGetInt32(out var quantity) || quantity <= 0 ||
                !root.TryGetProperty("averageFillPrice", out var priceNode) ||
                !priceNode.TryGetDecimal(out var price) || price <= 0)
                return false;
            action = new PaperAction(quantity, price);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryReadDesiredStop(string? json, out decimal stop)
    {
        stop = 0m;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("effectiveStop", out var node) &&
                   node.ValueKind == JsonValueKind.Number && node.TryGetDecimal(out stop) && stop > .05m;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal readonly record struct PaperAction(int Quantity, decimal Price);

    private sealed class ScaleWithdrawnException : Exception;

    private static async Task<bool> ScalingExpiredAsync(TradingDbContext db, LiveExecutionIntent intent,
        bool adding, CancellationToken token)
    {
        if (intent.SourceType == "MARKET_POSITION")
            return !await db.MarketPaperPositions.AsNoTracking()
                .AnyAsync(p => p.Id == intent.SourceId && p.Status == "Active", token);
        var exit = $"{intent.SourceId:N}-EXIT";
        var partial = $"{intent.SourceId:N}-PARTIAL";
        return await db.PaperBrokerEvents.AsNoTracking().AnyAsync(e => e.EventType == "OrderFilled" &&
            (e.ClientReference == exit || adding && e.ClientReference == partial), token);
    }

    private async Task MirrorAddOnAsync(TradingDbContext db, LiveExecutionIntent intent,
        int paperQuantity, decimal paperPrice, CancellationToken cancellationToken)
    {
        var instrument = await db.Instruments.AsNoTracking().SingleAsync(value =>
            value.Id == intent.InstrumentId, cancellationToken);
        var reference = Reference("LA", intent.SourceId);
        var prior = await broker.GetOrderAsync(reference, cancellationToken);
        if (prior is null && intent.Status == "Protected" &&
            !await ConfirmUnchangedExposureAsync(db, intent, cancellationToken)) return;
        if (intent.Status == "AddOnSubmitting" && prior is null)
            throw new BrokerOrderOutcomeUnknownException(reference);
        async Task ReserveAsync(CancellationToken token)
        {
            if (await ScalingExpiredAsync(db, intent, true, token)) throw new ScaleWithdrawnException();
            intent.BeginScaleAction("AddOnSubmitting");
            await db.SaveChangesAsync(token);
        }
        BrokerOrderSnapshot action;
        try
        {
            action = prior is null ? await SubmitPaperActionAsync(intent, instrument, Direction.Buy,
                paperQuantity, paperPrice, reference, cancellationToken, ReserveAsync) :
                await SettleActionAsync(prior, reference, paperQuantity, cancellationToken);
        }
        catch (ScaleWithdrawnException) { return; }
        if (action.FilledQuantity <= 0)
        {
            var restored = await broker.ConfirmProtectionAsync(intent.ProtectionId!, intent.FilledQuantity, intent.StopLoss, cancellationToken);
            intent.RetainProtectedRemainder("Add-on did not fill; original live stop verified. Manage actual size; block new entries.");
            await db.SaveChangesAsync(cancellationToken);
            await RecordScaleOutcomeAsync(db, intent, "AddOnOutcome", paperQuantity, paperPrice, action, restored, null, cancellationToken);
            return;
        }
        var resized = await broker.ModifyProtectionAsync(intent.ProtectionId!,
            checked(intent.FilledQuantity + action.FilledQuantity), intent.StopLoss,
            cancellationToken);
        intent.RecordAddOn(action.FilledQuantity, timeProvider.GetUtcNow());
        if (action.FilledQuantity != paperQuantity)
            intent.RetainProtectedRemainder("Partial add-on fill; live stop verified on actual quantity.");
        await db.SaveChangesAsync(cancellationToken);
        await RecordScaleOutcomeAsync(db, intent, "AddOnOutcome", paperQuantity, paperPrice, action, resized, null, cancellationToken);
    }

    private async Task MirrorPartialExitAsync(TradingDbContext db,
        LiveExecutionIntent intent, int paperQuantity, decimal paperPrice,
        CancellationToken cancellationToken)
    {
        if (paperQuantity <= 0 || paperQuantity >= intent.FilledQuantity)
            throw new InvalidOperationException("The paper partial is incompatible with live exposure.");
        var reference = Reference("LQ", intent.SourceId);
        var existingAction = await broker.GetOrderAsync(reference, cancellationToken);
        if (existingAction == null && intent.Status == "PartialSubmitting")
            existingAction = await ReadReservedSaleAsync(db, intent, reference, paperQuantity, cancellationToken);
        if (existingAction is null &&
            await AvailableManagedQuantityAsync(db, intent, cancellationToken) < intent.FilledQuantity)
        {
            if (intent.Status is not ("Protected" or "ProtectedScaleMismatch"))
                throw new InvalidOperationException("Broker position changed during a partial exit.");
            intent.BeginExternalReconciliation();
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        var instrument = await db.Instruments.AsNoTracking().SingleAsync(value =>
            value.Id == intent.InstrumentId, cancellationToken);
        if (instrument.LotSize <= 0 || paperQuantity % instrument.LotSize != 0)
            throw new InvalidOperationException("Partial quantity is not an executable whole lot.");
        // Reserve only the remaining units for the broker stop before issuing a
        // separate sell. If both orders race to fill, their combined quantities
        // can close but cannot exceed the managed long position.
        if (intent.Status == "PartialSubmitting" && existingAction is null)
            throw new BrokerOrderOutcomeUnknownException(reference);
        BrokerProtectionSnapshot? reserved = null;
        async Task ReserveAsync(CancellationToken token)
        {
            if (await ScalingExpiredAsync(db, intent, false, token)) throw new ScaleWithdrawnException();
            // Persist before reducing protection. A crash in this phase proves
            // no sell was sent and restart recovery restores the full stop.
            reserved = await PreparePartialProtectionAsync(intent, paperQuantity,
                async () => { await db.SaveChangesAsync(cancellationToken); },
                quantity => broker.ModifyProtectionAsync(intent.ProtectionId!, quantity, intent.StopLoss, cancellationToken),
                () => RestoreUnsentPartialProtectionAsync(db, intent, cancellationToken));
            if (reserved is null) throw new ScaleWithdrawnException();
        }
        BrokerOrderSnapshot action;
        try
        {
            action = existingAction is null ? await SubmitPaperActionAsync(intent, instrument, Direction.Sell,
                paperQuantity, paperPrice, reference, cancellationToken, ReserveAsync) :
                await SettleActionAsync(existingAction, reference, paperQuantity, cancellationToken);
        }
        catch (ScaleWithdrawnException) { return; }
        if (action.FilledQuantity <= 0)
        {
            var restored = await broker.ModifyProtectionAsync(intent.ProtectionId!, intent.FilledQuantity,
                intent.StopLoss, cancellationToken);
            intent.RetainProtectedRemainder("Live partial did not fill; full-size stop verified. Continue managing actual size.");
            await db.SaveChangesAsync(cancellationToken);
            await RecordScaleOutcomeAsync(db, intent, "PartialExitOutcome", paperQuantity, paperPrice, action, restored, reserved, cancellationToken);
            return;
        }
        BrokerProtectionSnapshot? adjusted = null;
        if (action.FilledQuantity < paperQuantity)
            adjusted = await broker.ModifyProtectionAsync(intent.ProtectionId!,
                intent.FilledQuantity - action.FilledQuantity, intent.StopLoss,
                cancellationToken);
        intent.RecordPartialExit(action.FilledQuantity, timeProvider.GetUtcNow());
        if (action.FilledQuantity != paperQuantity)
            intent.RetainProtectedRemainder("Partial sell filled less than requested; live stop verified on actual remainder.");
        await db.SaveChangesAsync(cancellationToken);
        await RecordScaleOutcomeAsync(db, intent, "PartialExitOutcome", paperQuantity, paperPrice, action, adjusted, reserved, cancellationToken);
    }

    internal static async Task<BrokerProtectionSnapshot?> PreparePartialProtectionAsync(
        LiveExecutionIntent intent, int quantity, Func<Task> persist,
        Func<int, Task<BrokerProtectionSnapshot>> resize, Func<Task> restore)
    {
        intent.BeginScaleAction("PartialProtectionResizing");
        await persist(); // Never modify broker protection if this write fails.
        try
        {
            var reserved = await resize(intent.FilledQuantity - quantity);
            intent.BeginPartialSubmission();
            await persist();
            return reserved;
        }
        catch
        {
            // This method NEVER sends an exit. Restoration is safe here even if
            // the resize response or the subsequent database acknowledgement was lost.
            intent.RecoverUnsentPartial();
            await restore();
            return null;
        }
    }

    private async Task RestoreUnsentPartialProtectionAsync(TradingDbContext db,
        LiveExecutionIntent intent, CancellationToken token)
    {
        if (intent.Status != "PartialProtectionResizing") throw new InvalidOperationException("Partial recovery phase mismatch.");
        var reference = Reference("LQ", intent.SourceId);
        if (await broker.GetOrderAsync(reference, token) is not null)
            throw new BrokerOrderOutcomeUnknownException(reference);
        var stop = await broker.GetOrderAsync(ProtectionReference(intent), token)
            ?? throw new BrokerOrderOutcomeUnknownException(intent.ProtectionId!);
        if (stop.BrokerOrderId != intent.ProtectionId)
            throw new BrokerOrderOutcomeUnknownException(intent.ProtectionId!);
        if (stop.FilledQuantity > 0 || stop.State is OrderState.Cancelled or OrderState.RejectedByBroker)
        {
            if (stop.State == OrderState.PartiallyFilled)
            {
                await broker.CancelProtectionAsync(intent.ProtectionId!, token);
                stop = await broker.GetOrderAsync(ProtectionReference(intent), token)
                    ?? throw new BrokerOrderOutcomeUnknownException(intent.ProtectionId!);
            }
            if (stop.State is not (OrderState.Filled or OrderState.Cancelled or OrderState.RejectedByBroker) ||
                stop.FilledQuantity < 0 || stop.FilledQuantity > intent.FilledQuantity)
                throw new BrokerOrderOutcomeUnknownException(intent.ProtectionId!);
            var remaining = intent.FilledQuantity - stop.FilledQuantity;
            if (await AvailableManagedQuantityAsync(db, intent, token) != remaining)
                throw new BrokerOrderOutcomeUnknownException(intent.ProtectionId!);
            if (remaining == 0)
            {
                intent.Closed(timeProvider.GetUtcNow());
                await db.SaveChangesAsync(token);
                return;
            }
            var instrument = await db.Instruments.AsNoTracking().SingleAsync(value => value.Id == intent.InstrumentId, token);
            if (instrument.LotSize <= 0 || remaining % instrument.LotSize != 0)
                throw new InvalidOperationException("Partial-recovery residual is not a whole lot.");
            intent.ReserveResidualProtection(remaining);
            await db.SaveChangesAsync(token);
            var residual = await broker.CreateProtectionAsync(new(Reference("LR", intent.Id), instrument.Id,
                instrument.TradingSymbol, instrument.Exchange, remaining, intent.StopLoss), token);
            await VerifyResidualProtectionAsync(db, intent, residual.BrokerProtectionId, token);
            return;
        }
        if (stop.State != OrderState.BrokerAcknowledged ||
            await AvailableManagedQuantityAsync(db, intent, token) != intent.FilledQuantity)
            throw new BrokerOrderOutcomeUnknownException(intent.ProtectionId!);
        var verified = await broker.ModifyProtectionAsync(intent.ProtectionId!, intent.FilledQuantity, intent.StopLoss, token);
        intent.RetainProtectedRemainder("Partial preparation interrupted; full live stop restored. Partial skipped; actual exposure remains managed.");
        await db.SaveChangesAsync(token);
        await TryRecordLiveEventAsync(db, intent, "PartialPreparationRecovered", new { verifiedStop = verified }, token);
    }

    private Task RecordScaleOutcomeAsync(TradingDbContext db, LiveExecutionIntent intent, string name,
        int paperQuantity, decimal paperPrice, BrokerOrderSnapshot action,
        BrokerProtectionSnapshot? verifiedStop, BrokerProtectionSnapshot? reservedStop, CancellationToken token) =>
        TryRecordLiveEventAsync(db, intent, name, new { paperQuantity, paperPrice, action.FilledQuantity,
            action.AverageFillPrice, action.PricedQuantity, action.BrokerOrderId, action.UpdatedAtUtc, verifiedStop, reservedStop, protectedRemainder = intent.FilledQuantity }, token);

    private async Task MirrorStopUpdateAsync(TradingDbContext db,
        LiveExecutionIntent intent, decimal paperStop, CancellationToken cancellationToken)
    {
        if (intent.ExternalReconciliationPending || paperStop <= .05m || paperStop == intent.StopLoss) return;
        if (intent.ExternalExitQuantity > 0 && paperStop < intent.StopLoss) return;
        if (!await ConfirmUnchangedExposureAsync(db, intent, cancellationToken)) return;
        var priorStop = intent.StopLoss;
        var protectionCallStartedAt = timeProvider.GetUtcNow();
        var protection = await broker.ModifyProtectionAsync(intent.ProtectionId!, intent.FilledQuantity,
            paperStop, cancellationToken);
        intent.AdjustProtectedExposure(intent.FilledQuantity, paperStop, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await TryRecordLiveEventAsync(db, intent, "StopModified",
            new { priorStop, requestedStop = paperStop,
                requestedLimit = broker.ProtectionLimit(paperStop),
                protection.BrokerProtectionId, protection.Status, protection.UpdatedAtUtc, protectionCallStartedAt, verifiedStop = protection },
            cancellationToken);
    }

    private async Task MirrorFinalExitAsync(TradingDbContext db,
        LiveExecutionIntent intent, decimal paperPrice, CancellationToken cancellationToken)
    {
        if (intent.Status is "Protected" or "ProtectedScaleMismatch")
        {
            intent.BeginFinalExit();
            await db.SaveChangesAsync(cancellationToken);
        }
        var finalReference = Reference("LX", intent.SourceId);
        var priorExit = await broker.GetOrderAsync(finalReference, cancellationToken);
        if (priorExit == null && intent.Status == "FinalSellSubmitting")
            priorExit = await ReadReservedSaleAsync(db, intent, finalReference, intent.FilledQuantity, cancellationToken);
        var protectionReference = ProtectionReference(intent);
        var stop = await broker.GetOrderAsync(protectionReference, cancellationToken)
                   ?? throw new BrokerOrderOutcomeUnknownException(protectionReference);
        if (stop.BrokerOrderId != intent.ProtectionId || stop.ClientReference != protectionReference)
            throw new BrokerOrderOutcomeUnknownException(protectionReference);
        if (HasConflictingExitFills(priorExit, stop))
            throw new InvalidOperationException(
                "Both broker exit and stop report fills; reconcile potential over-exit.");
        if (IsConfirmedFinalFill(priorExit, intent.FilledQuantity))
        {
            // A process may have stopped after the broker sold this leg but before
            // the intent was saved. The filled order reference, not aggregate
            // instrument quantity, proves this leg was closed.
            intent.Closed(timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await TryRecordLiveEventAsync(db, intent, "PaperExitRecovered",
                new { priorExit!.BrokerOrderId, priorExit.FilledQuantity,
                    priorExit.AverageFillPrice, priorExit.PricedQuantity, priorExit.UpdatedAtUtc }, cancellationToken);
            return;
        }
        if (stop.FilledQuantity > 0)
        {
            if (stop.State != OrderState.Filled || stop.FilledQuantity != intent.FilledQuantity)
                throw new InvalidOperationException(
                    "Broker stop partially sold this position; reconcile before another sell.");
            intent.Closed(timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await TryRecordLiveEventAsync(db, intent, "BrokerStopFilled",
                new { stop.BrokerOrderId, stop.FilledQuantity,
                    stop.AverageFillPrice, stop.PricedQuantity, stop.UpdatedAtUtc }, cancellationToken);
            return;
        }
        if (stop.State == OrderState.Cancelled && priorExit is not null &&
            priorExit.State is (OrderState.Cancelled or OrderState.RejectedByBroker))
        {
            await RestoreFinalRemainderAsync(db, intent, priorExit, cancellationToken);
            return;
        }
        // A process may have died after sending the sell. Absence of an order
        // in a single broker read isn't proof it wasn't submitted.
        if (intent.Status == "FinalSellSubmitting" && priorExit is null)
            throw new BrokerOrderOutcomeUnknownException(finalReference);
        var available = await AvailableManagedQuantityAsync(db, intent, cancellationToken);
        if (available < intent.FilledQuantity - (priorExit?.FilledQuantity ?? 0))
            throw new InvalidOperationException("Broker exposure is smaller than the paper exit.");
        var instrument = await db.Instruments.AsNoTracking().SingleAsync(value =>
            value.Id == intent.InstrumentId, cancellationToken);
        async Task ReserveSaleAsync(CancellationToken token)
        {
            if (stop.State != OrderState.Cancelled)
            {
                if (stop.State is not (OrderState.BrokerAcknowledged or OrderState.PartiallyFilled))
                    throw new InvalidOperationException("The broker stop is not cancellable for a paper exit.");
                await broker.CancelProtectionAsync(intent.ProtectionId!, token);
                var cancelled = await broker.GetOrderAsync(protectionReference, token);
                if (cancelled is not { State: OrderState.Cancelled, FilledQuantity: 0 } ||
                    cancelled.BrokerOrderId != intent.ProtectionId || cancelled.ClientReference != protectionReference)
                    throw new BrokerOrderOutcomeUnknownException(protectionReference);
            }
            intent.BeginFinalSell();
            await db.SaveChangesAsync(token);
        }
        // The stop is definitively cancelled before a full sell. A late broker
        // stop fill cannot combine with this order to create a short position.
        BrokerOrderSnapshot action;
        if (priorExit is not null && stop.State != OrderState.Cancelled)
            throw new BrokerOrderOutcomeUnknownException(protectionReference);
        if (priorExit is not null)
            action = await SettleActionAsync(priorExit, finalReference, intent.FilledQuantity, cancellationToken);
        else
        {
            action = await SubmitPaperActionAsync(intent, instrument, Direction.Sell,
                intent.FilledQuantity, paperPrice, finalReference, cancellationToken, ReserveSaleAsync);
        }
        if (!IsConfirmedFinalFill(action, intent.FilledQuantity))
        {
            await RestoreFinalRemainderAsync(db, intent, action, cancellationToken);
            return;
        }
        intent.Closed(timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await TryRecordLiveEventAsync(db, intent, "PaperExitFilled",
            new { paperPrice, requestedLimit = DirectionalLimitPrice(Direction.Sell, paperPrice),
                action.BrokerOrderId, action.FilledQuantity, action.AverageFillPrice, action.PricedQuantity,
                action.UpdatedAtUtc }, cancellationToken);
    }

    private async Task RestoreFinalRemainderAsync(TradingDbContext db, LiveExecutionIntent intent,
        BrokerOrderSnapshot sale, CancellationToken token)
    {
        var remaining = ConfirmedResidual(sale, intent.FilledQuantity);
        if (remaining <= 0 || await AvailableManagedQuantityAsync(db, intent, token) != remaining)
            throw new BrokerOrderOutcomeUnknownException(sale.ClientReference);
        var instrument = await db.Instruments.AsNoTracking().SingleAsync(x => x.Id == intent.InstrumentId, token);
        if (instrument.LotSize <= 0 || remaining % instrument.LotSize != 0)
            throw new InvalidOperationException("Residual is not a whole lot.");
        intent.ReserveResidualProtection(remaining);
        await db.SaveChangesAsync(token); // Never submit a second rescue stop after an ambiguous send.
        var stop = await broker.CreateProtectionAsync(new(Reference("LR", intent.Id), instrument.Id,
            instrument.TradingSymbol, instrument.Exchange, remaining, intent.StopLoss), token);
        await VerifyResidualProtectionAsync(db, intent, stop.BrokerProtectionId, token);
        if (sale.FilledQuantity > 0)
            await TryRecordLiveEventAsync(db, intent, "FinalSellPartFilled",
                new { sale.BrokerOrderId, sale.FilledQuantity, sale.AverageFillPrice, sale.PricedQuantity }, token);
    }

    internal static int ConfirmedResidual(BrokerOrderSnapshot sale, int exposure) =>
        sale.State is (OrderState.Cancelled or OrderState.RejectedByBroker) &&
        sale.FilledQuantity >= 0 && sale.FilledQuantity < exposure ? exposure - sale.FilledQuantity : 0;

    private async Task VerifyResidualProtectionAsync(TradingDbContext db, LiveExecutionIntent intent, string id,
        CancellationToken token)
    {
        var verifiedStop = await broker.ConfirmProtectionAsync(id, intent.FilledQuantity, intent.StopLoss, token);
        intent.ResidualProtected(id, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(token);
        await TryRecordLiveEventAsync(db, intent, "FinalExitResidualProtected",
            new { quantity = intent.FilledQuantity, brokerProtectionId = id, intent.StopLoss, verifiedStop }, token);
    }

    internal static bool IsConfirmedFinalFill(BrokerOrderSnapshot? order, int expectedQuantity) =>
        order is { State: OrderState.Filled } && expectedQuantity > 0 &&
        order.FilledQuantity == expectedQuantity;

    internal static bool HasConflictingExitFills(BrokerOrderSnapshot? exit,
        BrokerOrderSnapshot stop) => exit is { FilledQuantity: > 0 } &&
                                    stop.FilledQuantity > 0;

    private async Task<bool> ConfirmUnchangedExposureAsync(TradingDbContext db,
        LiveExecutionIntent intent, CancellationToken token)
    {
        if (await AvailableManagedQuantityAsync(db, intent, token) == intent.FilledQuantity) return true;
        intent.BeginExternalReconciliation();
        await db.SaveChangesAsync(token);
        return false;
    }

    private async Task<int> AvailableManagedQuantityAsync(TradingDbContext db,
        LiveExecutionIntent intent, CancellationToken cancellationToken)
    {
        var positions = await broker.GetPositionsAsync(cancellationToken);
        var actual = positions.Where(value => value.InstrumentId == intent.InstrumentId &&
            value.Direction == intent.Direction).Sum(value => value.Quantity);
        var other = await OwnIntents(db).AsNoTracking().Where(value =>
                value.Id != intent.Id && value.FilledQuantity > 0 &&
                value.Status != "Closed" && value.Status != "Rejected" &&
                value.InstrumentId == intent.InstrumentId && value.Direction == intent.Direction)
            .SumAsync(value => value.FilledQuantity, cancellationToken);
        return actual - other;
    }

    private async Task<BrokerOrderSnapshot> SubmitPaperActionAsync(LiveExecutionIntent intent,
        Instrument instrument, Direction direction, int quantity, decimal paperPrice,
        string clientReference, CancellationToken cancellationToken, Func<CancellationToken, Task>? beforeSend = null)
    {
        if (quantity <= 0 || instrument.LotSize <= 0 || quantity % instrument.LotSize != 0 || paperPrice <= 0)
            throw new InvalidOperationException("A paper action has invalid price or quantity.");
        var price = DirectionalLimitPrice(direction, paperPrice);
        var request = new BrokerOrderRequest(clientReference,
            intent.InstrumentId, direction, quantity, price,
            TradingSymbol: instrument.TradingSymbol, Exchange: instrument.Exchange,
            Segment: "FNO", Product: "NRML", OrderType: "LIMIT");
        var order = beforeSend == null ? await broker.SubmitAsync(request, cancellationToken) :
            await broker.SubmitEntryAsync(request, beforeSend, cancellationToken);
        return await SettleActionAsync(order, clientReference, quantity, cancellationToken);
    }

    private async Task<BrokerOrderSnapshot> SettleActionAsync(BrokerOrderSnapshot order, string clientReference,
        int quantity, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20 && order.FilledQuantity < quantity &&
                 order.State is (OrderState.BrokerAcknowledged or OrderState.PartiallyFilled); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            order = await broker.GetOrderAsync(clientReference, cancellationToken)
                    ?? throw new BrokerOrderOutcomeUnknownException(clientReference);
        }
        if (order.FilledQuantity < quantity &&
            order.State is (OrderState.BrokerAcknowledged or OrderState.PartiallyFilled))
        {
            var cancelled = await broker.CancelAsync(clientReference, cancellationToken);
            if (cancelled.State is not (OrderState.Cancelled or OrderState.Filled))
                throw new BrokerOrderOutcomeUnknownException(clientReference);
            order = await broker.GetOrderAsync(clientReference, cancellationToken)
                ?? throw new BrokerOrderOutcomeUnknownException(clientReference);
        }
        if (order.State is not (OrderState.Filled or OrderState.Cancelled or OrderState.RejectedByBroker))
            throw new BrokerOrderOutcomeUnknownException(clientReference);
        return order;
    }

    internal static decimal DirectionalLimitPrice(Direction direction, decimal paperPrice)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(paperPrice);
        var adjusted = direction == Direction.Buy ? paperPrice * 1.02m : paperPrice * .98m;
        var ticks = direction == Direction.Buy
            ? Math.Ceiling(adjusted / .05m) : Math.Floor(adjusted / .05m);
        return Math.Max(.05m, ticks * .05m);
    }

    private async Task<bool> ReconcileAsync(TradingDbContext db, CancellationToken cancellationToken,
        IReadOnlyCollection<BrokerPositionSnapshot>? observed = null)
    {
        var active = await OwnIntents(db).Where(value => value.Status == "Protected" || value.Status == "ProtectedScaleMismatch")
            .ToListAsync(cancellationToken);
        var actual = observed ?? await broker.GetPositionsAsync(cancellationToken);
        var recentlyClosed = await OwnIntents(db).AsNoTracking().Where(value =>
                value.Status == "Closed" &&
                value.CreatedAtUtc >= timeProvider.GetUtcNow().AddDays(-1))
            .Select(value => value.InstrumentId).Distinct().ToListAsync(cancellationToken);
        var unsettled = await OwnIntents(db).AsNoTracking().Where(value =>
                value.Status != "Closed" && value.Status != "Rejected" &&
                value.Status != "Protected" && value.Status != "ProtectedScaleMismatch")
            .Select(value => value.InstrumentId).Distinct().ToListAsync(cancellationToken);
        foreach (var instrumentId in recentlyClosed.Where(value =>
                     !active.Any(intent => intent.InstrumentId == value) &&
                     !unsettled.Contains(value)))
        {
            if (!actual.Any(value => value.InstrumentId == instrumentId)) continue;
            LogReconciliationBlocked(logger,
                $"Closed managed instrument {instrumentId:N} still has broker exposure.");
            return false;
        }
        var expected = active.Select(value => new ExpectedBrokerPosition(value.InstrumentId,
            value.Direction, value.FilledQuantity)).ToArray();
        var result = ReconcileManagedPositions(expected, actual, timeProvider.GetUtcNow());
        if (result.TradingPermitted) return true;
        // A DAY stop can legitimately execute before paper closes. Attribute the
        // fill to the exact protection order, never to a net position alone.
        foreach (var group in active.GroupBy(x => x.InstrumentId))
        {
            var held = actual.Where(x => x.InstrumentId == group.Key && x.Direction == Direction.Buy).Sum(x => x.Quantity);
            if (held >= group.Sum(x => x.FilledQuantity)) continue;
            foreach (var intent in group)
            {
                if (intent.ExternalReconciliationPending) continue;
                var stop = await broker.GetOrderAsync(ProtectionReference(intent), cancellationToken);
                if (!IsConfirmedFinalFill(stop, intent.FilledQuantity) || stop!.BrokerOrderId != intent.ProtectionId) continue;
                var competing = await broker.GetOrderAsync(Reference("LX", intent.SourceId), cancellationToken);
                if (competing is not null && (competing.FilledQuantity != 0 ||
                    competing.State is not (OrderState.Cancelled or OrderState.RejectedByBroker))) continue;
                intent.Closed(timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                await TryRecordLiveEventAsync(db, intent, "BrokerStopFilledBeforePaperExit",
                    new { stop.BrokerOrderId, stop.FilledQuantity, stop.AverageFillPrice, stop.PricedQuantity, stop.UpdatedAtUtc }, cancellationToken);
            }
        }
        LogReconciliationBlocked(logger, string.Join(" ", result.Mismatches));
        return false;
    }

    private async Task<LiveExecutionIntent?> DiscoverNiftyAsync(TradingDbContext db,
        DateTimeOffset armedAtUtc, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().AddSeconds(-options.Value.SignalMaximumAgeSeconds);
        var filledEntries = await EntryLedger.ReadAsync(db, """
            SELECT "EventType", "ClientReference", "PayloadJson" FROM trading.paper_broker_events
            WHERE "EventType" = 'OrderFilled' AND "ClientReference" LIKE '%-ENTRY'
              AND "OccurredAtUtc" >= $1 AND "OccurredAtUtc" >= $2 ORDER BY "OccurredAtUtc"
            """, r => new { EventType = r.GetString(0), ClientReference = r.GetString(1), PayloadJson = r.GetString(2) },
            cancellationToken, armedAtUtc, cutoff);
        foreach (var entry in filledEntries)
        {
            if (!TryParseNiftyEntrySignalId(entry.EventType, entry.ClientReference,
                    out var signalId)) continue;
            var exitReference = $"{signalId:N}-EXIT";
            var signal = (await EntryLedger.ReadAsync(db, """
                SELECT s."Id", s."InstrumentId",
                    EXISTS(SELECT 1 FROM trading.paper_broker_events
                           WHERE "ClientReference" = $2 AND "EventType" = 'OrderFilled'),
                    r."SnapshotJson"
                FROM trading.signals s
                LEFT JOIN trading.risk_decisions r ON r."SignalId" = s."Id" AND r."Approved"
                WHERE s."Id" = $1 AND NOT EXISTS(SELECT 1 FROM trading.live_execution_intents
                    WHERE "SourceType" = 'NIFTY' AND "SourceId" = s."Id")
                """, r => new { Id = r.GetGuid(0), InstrumentId = r.GetGuid(1), Exited = r.GetBoolean(2),
                    Proposal = r.IsDBNull(3) ? null : r.GetString(3) },
                cancellationToken, signalId, exitReference)).SingleOrDefault();
            if (signal is null) continue;
            if (signal.Exited)
            {
                var outcome = $"LiveParityMissed:{signalId:N}";
                if (!await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                        value.Market == TradingMarketCatalog.Nifty.Code &&
                        value.Outcome == outcome, cancellationToken))
                {
                    db.MarketStrategyAudits.Add(new MarketStrategyAudit(Guid.NewGuid(),
                        TradingMarketCatalog.Nifty.Code, signal.InstrumentId,
                        timeProvider.GetUtcNow(), outcome, 0m,
                        JsonSerializer.Serialize(new
                        {
                            signalId,
                            reason = "Paper trade exited before live discovery; no stale live entry was submitted."
                        })));
                    await db.SaveChangesAsync(cancellationToken);
                }
                continue;
            }
            if (signal.Proposal is null || !TryReadOptionProposal(signal.Proposal, out var proposal))
            {
                await NoteEntryAsync("nifty", signalId, signal.InstrumentId, "No approved readable option proposal.", cancellationToken);
                continue;
            }
            if (!TryReadPaperFilledQuantity(entry.PayloadJson, out var paperQuantity))
            {
                await NoteEntryAsync("nifty", signalId, signal.InstrumentId, "Paper fill quantity missing or invalid.", cancellationToken);
                continue;
            }
            var instrument = await ReadContractAsync(db, proposal.InstrumentId, true, cancellationToken);
            var routingIssue = ContractRoutingIssue(instrument, "NSE", paperQuantity);
            if (routingIssue is not null || instrument is null)
            {
                await NoteEntryAsync("nifty", signalId, signal.InstrumentId, routingIssue ?? "Active contract missing.", cancellationToken);
                continue;
            }
            return NewIntent("NIFTY", "NIFTY", signal.Id, instrument, paperQuantity, proposal.EntryPrice,
                proposal.StopLoss, proposal.Target);
        }
        return null;
    }

    private async Task<LiveExecutionIntent?> DiscoverMarketPositionAsync(TradingDbContext db,
        string market, DateTimeOffset armedAtUtc, CancellationToken cancellationToken, bool swing = false)
    {
        if (market.ToUpperInvariant() is not ("NIFTY" or "SENSEX")) return null;
        if (!options.Value.AllowedMarkets.Contains(market.ToUpperInvariant(),
                StringComparer.OrdinalIgnoreCase)) return null;
        var cutoff = timeProvider.GetUtcNow().AddSeconds(-options.Value.SignalMaximumAgeSeconds);
        if (swing && !SwingAutomationPolicy.ExchangeOpen(timeProvider.GetUtcNow())) return null;
        var sourceMarket = swing ? "swing-" + market : market;
        var sources = await EntryLedger.ReadAsync(db, """
            SELECT p."Id", p."Strategy", p."StopLoss", p."UnderlyingInstrumentId", p."OpenedAtUtc",
                   p."ExecutionInstrumentId", p."Quantity", p."EntryPrice", p."Target"
            FROM trading.market_paper_positions p
            WHERE p."Market" = $1 AND p."Status" = 'Active' AND p."OpenedAtUtc" >= $2 AND p."OpenedAtUtc" >= $3
              AND NOT EXISTS(SELECT 1 FROM trading.live_execution_intents i
                  WHERE i."SourceType" = 'MARKET_POSITION' AND i."SourceId" = p."Id")
            ORDER BY p."OpenedAtUtc"
            """, r => new { Id = r.GetGuid(0), Strategy = r.GetString(1), StopLoss = r.GetDecimal(2),
                UnderlyingInstrumentId = r.GetGuid(3), OpenedAtUtc = r.GetFieldValue<DateTimeOffset>(4),
                ExecutionInstrumentId = r.GetGuid(5), Quantity = r.GetInt32(6), EntryPrice = r.GetDecimal(7),
                Target = r.GetDecimal(8) }, cancellationToken, sourceMarket, armedAtUtc, cutoff);
        foreach (var source in sources)
        {
            if (!IsLiveBrokerProtectable(source.Strategy, source.StopLoss))
            {
                if (source.Strategy.StartsWith(IntradayExpansionPairService.StrategyPrefix,
                        StringComparison.Ordinal) ||
                    source.Strategy.StartsWith("PaperOnly|", StringComparison.Ordinal) ||
                    source.Strategy.StartsWith("Research|", StringComparison.Ordinal))
                {
                    var researchOnly = source.Strategy.StartsWith("PaperOnly|", StringComparison.Ordinal) ||
                        source.Strategy.StartsWith("Research|", StringComparison.Ordinal);
                    var outcome = $"LiveParityException:{source.Id:N}";
                    if (!await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                            value.Market == market && value.Outcome == outcome, cancellationToken))
                    {
                        db.MarketStrategyAudits.Add(new MarketStrategyAudit(Guid.NewGuid(), market,
                            source.UnderlyingInstrumentId, timeProvider.GetUtcNow(), outcome,
                            0m, JsonSerializer.Serialize(new
                            {
                                sourcePositionId = source.Id,
                                reason = researchOnly
                                    ? "Research-only strategy awaits explicit live promotion."
                                    : "Expansion-pair floor stop cannot be broker-protected; live pair blocked by owner choice."
                            })));
                        await db.SaveChangesAsync(cancellationToken);
                    }
                }
                else await NoteEntryAsync(market,source.Id,source.UnderlyingInstrumentId,
                    "Paper stop did not meet the broker protective-stop minimum.", cancellationToken);
                continue;
            }
            if (TryOtherPairedLeg(source.Strategy, out var otherStrategy))
            {
                var other = await db.MarketPaperPositions.AsNoTracking()
                    .SingleOrDefaultAsync(value => value.Market == market &&
                        value.Strategy == otherStrategy && value.OpenedAtUtc == source.OpenedAtUtc,
                        cancellationToken);
                if (other is null || other.Status != "Active" ||
                    !IsLiveBrokerProtectable(other.Strategy, other.StopLoss))
                {
                    await NoteEntryAsync(market,source.Id,source.UnderlyingInstrumentId,"Paired counterpart was not active and protectable.", cancellationToken);
                    continue;
                }
                var otherLiveStatus = await OwnIntents(db).AsNoTracking().Where(value =>
                        value.SourceType == "MARKET_POSITION" && value.SourceId == other.Id)
                    .Select(value => value.Status).FirstOrDefaultAsync(cancellationToken);
                if (otherLiveStatus is "Rejected" or "Closed" or "ReconciliationRequired")
                {
                    await NoteEntryAsync(market,source.Id,source.UnderlyingInstrumentId,$"Paired counterpart live intent was {otherLiveStatus}.", cancellationToken);
                    continue;
                }
            }
            var instrument = await ReadContractAsync(db, source.ExecutionInstrumentId, true, cancellationToken);
            var expectedExchange = market is "nifty" ? "NSE" : "BSE";
            var routingIssue = ContractRoutingIssue(instrument, expectedExchange, source.Quantity);
            if (routingIssue is not null || instrument is null)
            {
                await NoteEntryAsync(market,source.Id,source.UnderlyingInstrumentId,routingIssue ?? "Active contract missing.", cancellationToken);
                continue;
            }
            return NewIntent("MARKET_POSITION", market.ToUpperInvariant(), source.Id, instrument,
                source.Quantity, source.EntryPrice,
                source.StopLoss, source.Target, swing);
        }
        return null;
    }

    private sealed record EntryContract(Guid Id, string Exchange, string TradingSymbol, int LotSize);

    private static async Task<EntryContract?> ReadContractAsync(TradingDbContext db, Guid id, bool activeOnly,
        CancellationToken token) => (await EntryLedger.ReadAsync(db, """
            SELECT "Id", "Exchange", "TradingSymbol", "LotSize"
            FROM trading.instruments WHERE "Id" = $1 AND (NOT $2 OR "IsActive")
            """, r => new EntryContract(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3)),
            token, id, activeOnly)).SingleOrDefault();

    private LiveExecutionIntent NewIntent(string sourceType, string market, Guid sourceId,
        EntryContract instrument,
        int quantity, decimal entry, decimal stop, decimal target, bool swing = false)
    {
        var id = Guid.NewGuid();
        return new LiveExecutionIntent(id, sourceType, sourceId, market, instrument.Id, Direction.Buy,
            quantity, entry, stop, target, LiveClientReference(sourceId), timeProvider.GetUtcNow(), broker.Broker, broker.Account, swing);
    }

    internal static string LiveClientReference(Guid sourceId) => Reference("LE", sourceId);

    internal static bool IsDefinitivePreSubmissionRejection(LiveExecutionIntent intent) =>
        intent.Status == "ReconciliationRequired" && intent.BrokerOrderId is null &&
        intent.LastError is { } error &&
        (error.Contains("returned 400", StringComparison.Ordinal) ||
         error.Contains("returned 401", StringComparison.Ordinal) ||
         error.Contains("returned 403", StringComparison.Ordinal) ||
         error.Contains("returned 422", StringComparison.Ordinal));

    internal static bool IsLiveBrokerProtectable(string strategy, decimal stopLoss) =>
        !strategy.StartsWith("PaperOnly|", StringComparison.Ordinal) &&
        !strategy.StartsWith("Research|", StringComparison.Ordinal) && stopLoss > .05m;

    internal static bool TryOtherPairedLeg(string strategy, out string otherStrategy)
    {
        otherStrategy = string.Empty;
        var prefix = strategy.StartsWith("Hero Zero|", StringComparison.Ordinal)
            ? "Hero Zero|"
            : strategy.StartsWith(IntradayExpansionPairService.StrategyPrefix,
                StringComparison.Ordinal)
                ? IntradayExpansionPairService.StrategyPrefix
                : null;
        if (prefix is null) return false;
        var suffix = strategy.LastIndexOf('|');
        if (suffix < prefix.Length) return false;
        var side = strategy[(suffix + 1)..];
        if (side is not ("CE" or "PE")) return false;
        otherStrategy = strategy[..(suffix + 1)] + (side == "CE" ? "PE" : "CE");
        return true;
    }

    internal async Task SubmitAndProtectAsync(TradingDbContext db, LiveExecutionIntent intent,
        CancellationToken cancellationToken, BrokerOrderSnapshot? recovered = null)
    {
        if (intent.ExecutionBroker != broker.Broker || intent.ExecutionAccount != broker.Account)
            throw new InvalidOperationException("Execution account differs from immutable trade ownership.");
        var instrument = await ReadContractAsync(db, intent.InstrumentId, false, cancellationToken)
            ?? throw new InvalidOperationException("Execution contract was missing.");
        try
        {
            if (intent.StopLoss <= .05m)
                throw new InvalidOperationException("Paper stop cannot be protected by a valid stop-limit order.");
            BrokerOrderSnapshot order;
            DateTimeOffset? paperAt = null, beforeSendAt = null, acknowledgedAt = null;
            var checksStartedAt = timeProvider.GetUtcNow();
            if (intent.Status == "Pending")
            {
                if (recovered is not null) throw new InvalidOperationException("Cannot resume an unsent order.");
                await using var routeScope = scopeFactory.CreateAsyncScope();
                var currentRoute = await routeScope.ServiceProvider.GetRequiredService<ILiveTradingArmService>().GetRoutingAsync(cancellationToken);
                if (currentRoute.ForMarket(intent.Market) is not { Armed: true } selected || selected.ExecutionBroker != broker.Broker)
                {
                    intent.Reject("Execution selection changed before submission.", timeProvider.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken);
                    return;
                }
                if (ExpiredPaperEntry(await UnchangedPaperEntryAsync(db, intent, cancellationToken), timeProvider.GetUtcNow()))
                {
                    intent.Reject("Paper entry expired, closed or changed before live submission.", timeProvider.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken);
                    return;
                }
                var sameContract = await broker.GetPositionsAsync(cancellationToken);
                var managed = await EntryLedger.ReadAsync(db, """
                    SELECT "Direction", "FilledQuantity" FROM trading.live_execution_intents
                    WHERE "ExecutionBroker" = $1 AND "ExecutionAccount" = $2
                      AND "Id" <> $3 AND "InstrumentId" = $4 AND "Status" = 'Protected'
                    """, r => new ExpectedBrokerPosition(intent.InstrumentId, (Direction)r.GetInt32(0), r.GetInt32(1)),
                    cancellationToken, broker.Broker, broker.Account, intent.Id, intent.InstrumentId);
                if (!HasOnlyManagedExposure(intent.InstrumentId, managed, sameContract))
                    throw new InvalidOperationException(
                        "Broker contract has unmanaged exposure; reconcile before opening a live entry.");
                // Market data and execution routing are independent. This adapter
                // may provide Groww or Upstox data; broker remains the immutable
                // execution broker/account chosen when the live intent was created.
                TimeSpan? maximumAge = intent.IsSwing ? null : TimeSpan.FromSeconds(Math.Min(30,
                    (routeScope.ServiceProvider.GetService<IOptions<MarketDataOptions>>()?.Value ?? new MarketDataOptions()).MaximumAgeSeconds));
                var check = await LiveEntryQuoteVerifier.CheckAsync(
                    PaperMarketDataGateway.Resolve(routeScope.ServiceProvider),
                    new(instrument.Exchange, "FNO", instrument.TradingSymbol), timeProvider, maximumAge, intent.StopLoss, cancellationToken,
                    routeScope.ServiceProvider.GetService<ProtectionQuoteCache>());
                if (!check.Allowed)
                {
                    intent.Reject(check.Reason, timeProvider.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken);
                    await NoteEntryAsync(intent.Market.ToLowerInvariant(), intent.SourceId, intent.InstrumentId,
                        check.Reason, cancellationToken);
                    return;
                }
                // The quote request can take time: never revive an aged paper entry.
                if (intent.IsSwing && (!SwingAutomationPolicy.ExchangeOpen(timeProvider.GetUtcNow()) ||
                    check.Quote is not { } swingQuote || swingQuote.BidPrice <= intent.StopLoss ||
                    swingQuote.OfferQuantity < intent.Quantity || swingQuote.BidQuantity < intent.Quantity ||
                    swingQuote.OfferPrice > intent.RequestedEntry * 1.02m))
                {
                    intent.Reject("Swing execution price/depth or session changed after paper admission.", timeProvider.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken); return;
                }
                await TryRecordLiveEventAsync(db, intent, "EntryDataVerified", new
                { dataSource = check.Source, check.ObservedAtUtc, executionBroker = broker.Broker }, cancellationToken);
                intent.BeginEntrySubmission();
                await db.SaveChangesAsync(cancellationToken);
                order = await broker.SubmitEntryAsync(new BrokerOrderRequest(intent.ClientReference,
                    instrument.Id, intent.Direction, intent.Quantity,
                    DirectionalLimitPrice(intent.Direction, intent.RequestedEntry),
                    TradingSymbol: instrument.TradingSymbol, Exchange: instrument.Exchange,
                    Segment: "FNO", Product: "NRML", OrderType: "LIMIT"), VerifyBeforeSendAsync, cancellationToken);
                acknowledgedAt = timeProvider.GetUtcNow();

                async Task VerifyBeforeSendAsync(CancellationToken token)
                {
                    // Broker lookups and rate limits can outlast the original
                    // admission. Never re-date the quote or resize a late buy.
                    var route = await routeScope.ServiceProvider.GetRequiredService<ILiveTradingArmService>().GetRoutingAsync(token);
                    if (route.ForMarket(intent.Market) is not { Armed: true } latest || latest.ExecutionBroker != broker.Broker)
                        throw new EntryWithdrawnException("Live selection changed during data verification; no order submitted.");
                    var sourceAt = await UnchangedPaperEntryAsync(db, intent, token);
                    var now = timeProvider.GetUtcNow();
                    if (ExpiredPaperEntry(sourceAt, now) || intent.IsSwing && !SwingAutomationPolicy.ExchangeOpen(now))
                        throw new EntryWithdrawnException("Paper entry expired, closed or changed before live submission.");
                    var finalQuote = LiveEntryQuoteVerifier.EvaluateEntry(check.Quote!, now, maximumAge, intent.StopLoss);
                    if (!finalQuote.Allowed) throw new EntryWithdrawnException(finalQuote.Reason);
                    token.ThrowIfCancellationRequested();
                    paperAt = sourceAt;
                    beforeSendAt = now;
                }
            }
            else
            {
                if (recovered is null || intent.Status is not ("Submitted" or "EntrySubmitting" or "PartiallyFilled" or "FilledUnprotected"))
                    throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                order = recovered;
                CheckRecoveredOrder(order);
            }
            if (intent.Status == "EntrySubmitting")
            {
                intent.Submitted(order.BrokerOrderId, timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }
            // Read a new buy once ahead of the normal cadence. A missing, empty or
            // partial book this early must not trigger cancellation, a resend or a
            // shorter fill window. Only an exact full fill can advance protection.
            var firstWait = 500;
            var earlierQuantity = 0;
            if (!intent.IsSwing && beforeSendAt.HasValue && order.State == OrderState.BrokerAcknowledged && order.FilledQuantity == 0)
            {
                var pollStarted = timeProvider.GetTimestamp();
                await Task.Delay(TimeSpan.FromMilliseconds(150), timeProvider, cancellationToken);
                // This extra read must not turn a short network interruption
                // into a failed entry. Keep the original 500 ms poll as fallback.
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probe.CancelAfter(TimeSpan.FromMilliseconds(350));
                BrokerOrderSnapshot? early = null;
                try { early = await broker.GetOrderAsync(intent.ClientReference, probe.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                catch (TimeoutException) { }
                catch (GrowwApiException ex) when (ex.StatusCode is 408 or >= 500) { }
                catch (Infrastructure.Broker.Upstox.UpstoxExecutionException ex) when (ex.HttpStatus is 408 or >= 500) { }
                catch (HttpRequestException ex) when (ex.GetType() == typeof(HttpRequestException) && ex.StatusCode == null) { }
                cancellationToken.ThrowIfCancellationRequested();
                if (early is not null)
                {
                    CheckRecoveredOrder(early);
                    earlierQuantity = early.FilledQuantity;
                    if (early.State == OrderState.Filled && early.FilledQuantity == intent.Quantity)
                        order = early;
                }
                firstWait = (int)Math.Max(0, Math.Ceiling(500 - timeProvider.GetElapsedTime(pollStarted).TotalMilliseconds));
            }
            for (var attempt = 0; attempt < 20 &&
                     order.FilledQuantity == 0 && order.State is not
                     (OrderState.Cancelled or OrderState.RejectedByBroker or
                      OrderState.ReconciliationRequired); attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(attempt == 0 ? firstWait : 500), timeProvider, cancellationToken);
                order = await broker.GetOrderAsync(intent.ClientReference, cancellationToken)
                        ?? throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                CheckRecoveredOrder(order);
                if (order.FilledQuantity < earlierQuantity)
                    throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
            }
            if (order.FilledQuantity <= 0)
            {
                if (order.FilledQuantity == 0 && order.State is
                    (OrderState.RejectedByBroker or OrderState.Cancelled))
                {
                    intent.Reject("Entry was declined or cancelled without a broker fill.",
                        timeProvider.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken);
                    return;
                }
                if (order.State is OrderState.BrokerAcknowledged or OrderState.PartiallyFilled)
                {
                    var cancelled = await broker.CancelAsync(intent.ClientReference, cancellationToken);
                    if (cancelled.State is not (OrderState.Cancelled or OrderState.Filled))
                        throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                    // Cancellation acknowledgement can race a fill. Never treat its
                    // pre-cancel snapshot as proof that no position exists.
                    order = await broker.GetOrderAsync(intent.ClientReference, cancellationToken)
                        ?? throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                    CheckRecoveredOrder(order);
                    if (order.State is not (OrderState.Cancelled or OrderState.Filled))
                        throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                    if (order.FilledQuantity == 0)
                    {
                        intent.Reject("Entry limit order was not filled before its timeout.", timeProvider.GetUtcNow());
                        await db.SaveChangesAsync(cancellationToken);
                        return;
                    }
                }
                if (order.FilledQuantity <= 0) throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
            }
            if (order.FilledQuantity < order.RequestedQuantity && order.State != OrderState.Cancelled)
            {
                var cancelled = await broker.CancelAsync(intent.ClientReference, cancellationToken);
                if (cancelled.State is not (OrderState.Cancelled or OrderState.Filled))
                    throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                order = await broker.GetOrderAsync(intent.ClientReference, cancellationToken)
                    ?? throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
                CheckRecoveredOrder(order);
                if (order.State is not (OrderState.Cancelled or OrderState.Filled) || order.FilledQuantity <= 0)
                    throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
            }
            if (recovered is not null &&
                (order.State is not (OrderState.Filled or OrderState.Cancelled) ||
                 instrument.LotSize <= 0 || order.FilledQuantity % instrument.LotSize != 0 ||
                 await AvailableManagedQuantityAsync(db, intent, cancellationToken) != order.FilledQuantity))
                throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
            var fillPriceMissing = order.AverageFillPrice is null;
            var fillConfirmedAt = timeProvider.GetUtcNow();
            // Groww can report a filled quantity before its trades endpoint has a
            // price. Protect the real position using the paper stop anyway, then
            // block further live entries until its fill price is reconciled.
            intent.Filled(order.FilledQuantity,
                order.AverageFillPrice ?? intent.RequestedEntry);
            await db.SaveChangesAsync(cancellationToken);
            intent.BeginProtection();
            await db.SaveChangesAsync(cancellationToken); // crash here blocks duplicate stop creation
            var protectionCallStartedAt = timeProvider.GetUtcNow();
            var protection = await broker.CreateProtectionAsync(new BrokerProtectionRequest(
                ProtectionReference(intent), instrument.Id, instrument.TradingSymbol,
                instrument.Exchange, order.FilledQuantity, intent.StopLoss),
                cancellationToken);
            intent.Protected(protection.BrokerProtectionId, timeProvider.GetUtcNow());
            if (fillPriceMissing)
                intent.FlagParityMismatch("Broker fill price is unavailable; protected exposure needs reconciliation.");
            if (order.FilledQuantity != intent.Quantity)
                intent.FlagParityMismatch("Broker entry only partially filled; paper quantity differs from live exposure.");
            await MarkControlledTestCompleteAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await TryRecordLiveEventAsync(db, intent, "EntryFilledAndProtected",
                new { order.BrokerOrderId, order.FilledQuantity,
                    order.AverageFillPrice, order.PricedQuantity, entryObservedAtUtc = order.UpdatedAtUtc,
                    entryClock = new { paperAt, intent.CreatedAtUtc, checksStartedAt, beforeSendAt,
                        acknowledgedAt, fillConfirmedAt, full = order.FilledQuantity == intent.Quantity },
                    protection.BrokerProtectionId, protection.StopLoss,
                    protectiveLimit = broker.ProtectionLimit(protection.StopLoss),
                    protectionObservedAtUtc = protection.UpdatedAtUtc, protectionCallStartedAt, verifiedStop = protection }, cancellationToken);
            // The paper source may have closed while Groww filled and protected
            // the entry. Recheck its durable lifecycle without another poll delay.
            wakeSignal.Notify();

            void CheckRecoveredOrder(BrokerOrderSnapshot snapshot)
            {
                if (intent.ProtectionId is not null || intent.ExternalReconciliationPending ||
                    string.IsNullOrWhiteSpace(snapshot.BrokerOrderId) ||
                    intent.BrokerOrderId is not null && snapshot.BrokerOrderId != intent.BrokerOrderId ||
                    snapshot.ClientReference != intent.ClientReference || snapshot.InstrumentId != intent.InstrumentId ||
                    snapshot.Direction != Direction.Buy || intent.Direction != Direction.Buy ||
                    snapshot.RequestedQuantity != intent.Quantity || snapshot.FilledQuantity > intent.Quantity ||
                    snapshot.FilledQuantity < 0 || intent.FilledQuantity > 0 && intent.FilledQuantity != snapshot.FilledQuantity ||
                    snapshot.State == OrderState.ReconciliationRequired)
                    throw new BrokerOrderOutcomeUnknownException(intent.ClientReference);
            }
        }
        catch (EntryWithdrawnException exception) when (intent.Status == "EntrySubmitting")
        {
            intent.Reject(exception.Message, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (GrowwApiException exception) when (intent.BrokerOrderId is null &&
                                                   exception.StatusCode is 400 or 401 or 403 or 422)
        {
            intent.Reject(exception.Message, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            throw;
        }
        catch (DbUpdateException) { throw; }
        catch (Exception) when (intent.Status == "ProtectionSubmitting" && !intent.IsSwing &&
                                intent.ExecutionBroker == "Groww" && !cancellationToken.IsCancellationRequested)
        {
            // The broker may already hold this stop. Retain its recoverable phase and reference.
            await HoldStopRecoveryAsync(db, intent, cancellationToken);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            intent.RequireReconciliation(exception.Message);
            await db.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    private async Task MarkControlledTestCompleteAsync(TradingDbContext db,
        CancellationToken cancellationToken)
    {
        var testKey = broker.Broker == "Groww" ? ControlledTestKey : $"{ControlledTestKey}:{broker.Broker}:{broker.Account}";
        if (await db.ApplicationSettings.AnyAsync(value => value.Mode == TradingMode.Live &&
                value.Key == testKey, cancellationToken)) return;
        db.ApplicationSettings.Add(new ApplicationSetting(Guid.NewGuid(), TradingMode.Live,
            testKey, "true", timeProvider.GetUtcNow()));
    }

    private async Task TryRecordLiveEventAsync(TradingDbContext db,
        LiveExecutionIntent intent, string eventName, object details,
        CancellationToken cancellationToken)
    {
        var atUtc = timeProvider.GetUtcNow();
        var audit = new MarketStrategyAudit(Guid.NewGuid(), intent.Market.ToLowerInvariant(),
            intent.InstrumentId, atUtc, "LiveExecution:" + eventName, 0m,
            JsonSerializer.Serialize(new
            {
                version = 2, intent.ExecutionBroker, intent.ExecutionAccount,
                sourceIdCompact = intent.SourceId.ToString("N"),
                intentId = intent.Id,
                intent.SourceType,
                intent.Market,
                intent.Status,
                observedAtUtc = atUtc,
                details
            }));
        try
        {
            db.MarketStrategyAudits.Add(audit);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            db.Entry(audit).State = EntityState.Detached;
            LogTelemetryPersistenceFailed(logger, exception, intent.Id);
        }
    }

    private static string Reference(string prefix, Guid id) => prefix + id.ToString("N")[..16];

    internal static bool TryParseNiftyEntrySignalId(string eventType, string clientReference,
        out Guid signalId)
    {
        signalId = Guid.Empty;
        const string suffix = "-ENTRY";
        return eventType == "OrderFilled" && clientReference.EndsWith(suffix, StringComparison.Ordinal) &&
               Guid.TryParseExact(clientReference[..^suffix.Length], "N", out signalId);
    }

    internal static BrokerReconciliationResult ReconcileManagedPositions(
        IReadOnlyCollection<ExpectedBrokerPosition> expectedPositions,
        IReadOnlyCollection<BrokerPositionSnapshot> actualPositions,
        DateTimeOffset observedAtUtc)
    {
        var expectedMap = expectedPositions.GroupBy(value => (value.InstrumentId, value.Direction))
            .ToDictionary(group => group.Key, group => group.Sum(value => value.Quantity));
        var actualMap = actualPositions.GroupBy(value => (value.InstrumentId, value.Direction))
            .ToDictionary(group => group.Key, group => group.Sum(value => value.Quantity));
        var mismatches = new List<string>();
        foreach (var key in expectedMap.Keys)
        {
            actualMap.TryGetValue(key, out var observed);
            var expected = expectedMap[key];
            if (expected != observed)
                mismatches.Add($"{key.InstrumentId:N}/{key.Direction}: expected {expected}, actual {observed}.");
        }
        return new BrokerReconciliationResult(mismatches.Count == 0, mismatches.Count == 0,
            mismatches, observedAtUtc);
    }

    internal static bool HasOnlyManagedExposure(Guid instrumentId,
        IReadOnlyCollection<ExpectedBrokerPosition> managed,
        IReadOnlyCollection<BrokerPositionSnapshot> actual)
    {
        foreach (var direction in new[] { Direction.Buy, Direction.Sell })
        {
            if (managed.Where(value => value.InstrumentId == instrumentId &&
                    value.Direction == direction).Sum(value => value.Quantity) !=
                actual.Where(value => value.InstrumentId == instrumentId &&
                    value.Direction == direction).Sum(value => value.Quantity)) return false;
        }
        return true;
    }

    internal static bool TryReadOptionProposal(string json, out OptionProposal proposal)
    {
        proposal = default;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("optionProposal", out var node) ||
                node.ValueKind != JsonValueKind.Object) return false;
            proposal = new(node.GetProperty("instrumentId").GetGuid(),
                node.GetProperty("proposedEntry").GetDecimal(),
                node.GetProperty("proposedStopLoss").GetDecimal(),
                node.GetProperty("proposedTarget").GetDecimal());
            return proposal.InstrumentId != Guid.Empty && proposal.EntryPrice > 0 &&
                   proposal.StopLoss > 0 && proposal.Target > 0;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    internal static bool TryReadPaperFilledQuantity(string json, out int quantity)
    {
        quantity = 0;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("cumulativeFilledQuantity", out var node) ||
                node.ValueKind != JsonValueKind.Number || !node.TryGetInt32(out quantity) || quantity <= 0)
            {
                quantity = 0;
                return false;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal readonly record struct OptionProposal(Guid InstrumentId, decimal EntryPrice,
        decimal StopLoss, decimal Target);

    [LoggerMessage(LogLevel.Error, "Automatic live execution cycle failed closed.")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Critical, "Live broker reconciliation blocked entries: {mismatches}")]
    private static partial void LogReconciliationBlocked(ILogger logger, string mismatches);

    [LoggerMessage(LogLevel.Warning, "Live execution telemetry persistence failed for intent {intentId}")]
    private static partial void LogTelemetryPersistenceFailed(ILogger logger,
        Exception exception, Guid intentId);
}
