using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Auditing;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Risk;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed class EfPaperLifecycleAuditStore(
    TradingDbContext dbContext,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) : IPaperLifecycleAuditStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static Task<bool> SignalExists(TradingDbContext db, Guid id, CancellationToken token) =>
        db.Signals.AnyAsync(s => s.Id == id, token);

    private static Task<Strategy?> FindStrategy(TradingDbContext db, string code, CancellationToken token) =>
        db.Strategies.SingleOrDefaultAsync(s => s.Code == code, token);

    private static Task<StrategyVersion?> FindVersion(TradingDbContext db, Guid id, string version, CancellationToken token) =>
        db.StrategyVersions.SingleOrDefaultAsync(s => s.StrategyId == id && s.Version == version, token);

    private static Task<bool> HasRisk(TradingDbContext db, Guid id, CancellationToken token) =>
        db.RiskDecisions.AnyAsync(r => r.SignalId == id, token);

    // Run the same parameterised reads as the real journal. No signal, order,
    // decision or risk response is cached, constructed or written by this path.
    internal static async Task PrimeReadsAsync(TradingDbContext db, CancellationToken token)
    {
        await SignalExists(db, Guid.Empty, token);
        await FindStrategy(db, string.Empty, token);
        await FindVersion(db, Guid.Empty, string.Empty, token);
        await HasRisk(db, Guid.Empty, token);
        await EfPaperKillSwitchService.ActiveAsync(db, token);
    }

    public async Task PersistSignalAsync(
        StrategySignal signal,
        CancellationToken cancellationToken)
    {
        if (await SignalExists(dbContext, signal.SignalId, cancellationToken))
        {
            return;
        }

        var strategy = await FindStrategy(dbContext, signal.StrategyId, cancellationToken);
        if (strategy is null)
        {
            strategy = new Strategy(Guid.NewGuid(), signal.StrategyId,
                HumaniseStrategyName(signal.StrategyId), timeProvider.GetUtcNow());
            dbContext.Strategies.Add(strategy);
        }

        var version = await FindVersion(dbContext, strategy.Id, signal.StrategyVersion, cancellationToken);
        if (version is null)
        {
            version = new StrategyVersion(
                Guid.NewGuid(),
                strategy.Id,
                signal.StrategyVersion,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{signal.StrategyId}:{signal.StrategyVersion}"))),
                timeProvider.GetUtcNow());
            dbContext.StrategyVersions.Add(version);
        }

        var reasons = JsonSerializer.Serialize(new
        {
            supporting = signal.SupportingReasons,
            opportunity = signal.Opportunity,
            indexConfirmationLevel = signal.IndexConfirmationLevel,
            invalidating = signal.InvalidatingReasons,
            entryType = signal.EntryType,
            rewardToRiskRatio = signal.RewardToRiskRatio,
            regime = signal.Regime
        }, JsonOptions);
        dbContext.Signals.Add(new Signal(
            signal.SignalId,
            version.Id,
            signal.InstrumentId,
            signal.Direction,
            signal.ProposedEntry,
            signal.ProposedStopLoss,
            signal.ProposedTarget,
            signal.Confidence,
            signal.MarketDataTimestampUtc,
            signal.ExpiresAtUtc,
            $"{signal.StrategyId}:{signal.StrategyVersion}:{signal.SignalId:N}",
            reasons));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static string HumaniseStrategyName(string strategyId) => string.Join(' ',
        strategyId.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    public async Task PersistRiskDecisionAsync(
        Guid signalId,
        RiskDecisionResult decision,
        CancellationToken cancellationToken,
        PaperOptionExecutionProposal? optionProposal = null)
    {
        if (await HasRisk(dbContext, signalId, cancellationToken))
        {
            return;
        }

        dbContext.RiskDecisions.Add(new RiskDecision(
            Guid.NewGuid(),
            signalId,
            decision.Approved,
            decision.ApprovedQuantity,
            JsonSerializer.Serialize(decision.RejectionReasons, JsonOptions),
            JsonSerializer.Serialize(new
            {
                decision.FinalStopLoss,
                decision.FinalTarget,
                decision.RiskAmount,
                decision.CapitalExposure,
                optionProposal
            }, JsonOptions),
            timeProvider.GetUtcNow()));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task PersistReportAsync(
        PaperTradeReport report,
        CancellationToken cancellationToken)
    {
        var correlationId = report.Signal.SignalId.ToString("N");
        if (await dbContext.AuditLogs.AnyAsync(
                value => value.Action == "PaperTradeClosed" &&
                         value.CorrelationId == correlationId,
                cancellationToken))
        {
            return;
        }

        await auditWriter.WriteAsync(new AuditEntry(
            "paper-lifecycle",
            "PaperTradeClosed",
            "Signal",
            correlationId,
            "Deterministic paper lifecycle completed.",
            "{}",
            JsonSerializer.Serialize(new
            {
                entryOrder = report.EntryOrder,
                exitOrder = report.ExitOrder,
                report.RealisedPnl,
                report.ClosedAtUtc
            }, JsonOptions),
            correlationId,
            report.ClosedAtUtc),
            cancellationToken);
    }
}
