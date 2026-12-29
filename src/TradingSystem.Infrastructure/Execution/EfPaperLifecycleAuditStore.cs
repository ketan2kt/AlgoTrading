using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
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

    // Only IDs are needed. A single read also covers the first-ever signal for a
    // strategy. Keep writes, uniqueness and retries under the original context.
    private static Task<(bool Exists, Guid? Strategy, Guid? Version)> LookupAsync(
        TradingDbContext db, Guid id, string code, string version, CancellationToken token) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                cmd.CommandText = """
                    SELECT EXISTS(SELECT 1 FROM trading.signals WHERE "Id" = @id), s."Id", v."Id"
                    FROM (VALUES (1)) AS anchor(n)
                    LEFT JOIN trading.strategies s ON s."Code" = @code
                    LEFT JOIN trading.strategy_versions v ON v."StrategyId" = s."Id" AND v."Version" = @version
                    """;
                cmd.Parameters.Add(new NpgsqlParameter("id", id));
                cmd.Parameters.Add(new NpgsqlParameter("code", code));
                cmd.Parameters.Add(new NpgsqlParameter("version", version));
                await using var row = await cmd.ExecuteReaderAsync(ct);
                if (!await row.ReadAsync(ct)) throw new InvalidOperationException("Journal identity check returned no row.");
                var found = (row.GetBoolean(0), row.IsDBNull(1) ? (Guid?)null : row.GetGuid(1),
                    row.IsDBNull(2) ? (Guid?)null : row.GetGuid(2));
                if (await row.ReadAsync(ct)) throw new InvalidOperationException("Ambiguous strategy identity.");
                return found;
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }, token);

    private static Task<bool> HasRisk(TradingDbContext db, Guid id, CancellationToken token) =>
        db.RiskDecisions.AnyAsync(r => r.SignalId == id, token);

    // Run the same parameterised reads as the real journal. No signal, order,
    // decision or risk response is cached, constructed or written by this path.
    internal static async Task PrimeReadsAsync(TradingDbContext db, CancellationToken token)
    {
        await LookupAsync(db, Guid.Empty, string.Empty, string.Empty, token);
        await HasRisk(db, Guid.Empty, token);
        await EfPaperKillSwitchService.ActiveAsync(db, token);
    }

    public async Task PersistSignalAsync(
        StrategySignal signal,
        CancellationToken cancellationToken)
    {
        var lookup = await LookupAsync(dbContext, signal.SignalId, signal.StrategyId, signal.StrategyVersion, cancellationToken);
        if (lookup.Exists)
        {
            return;
        }

        var strategyId = lookup.Strategy ?? Guid.NewGuid();
        if (lookup.Strategy is null)
        {
            var strategy = new Strategy(strategyId, signal.StrategyId,
                HumaniseStrategyName(signal.StrategyId), timeProvider.GetUtcNow());
            dbContext.Strategies.Add(strategy);
        }

        var versionId = lookup.Version ?? Guid.NewGuid();
        if (lookup.Version is null)
        {
            var version = new StrategyVersion(
                versionId,
                strategyId,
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
            versionId,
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
