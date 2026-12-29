using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Auditing;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Risk;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class EfPaperLifecycleAuditStore(
    TradingDbContext dbContext,
    IAuditWriter auditWriter,
    TimeProvider timeProvider) : IPaperLifecycleAuditStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record SignalEvidence(IReadOnlyList<string> Supporting, EntryOpportunity? Opportunity,
        decimal? IndexConfirmationLevel, IReadOnlyList<string> Invalidating, SignalEntryType EntryType,
        decimal RewardToRiskRatio, MarketRegime Regime);
    private sealed record RiskEvidence(decimal FinalStopLoss, decimal FinalTarget, decimal RiskAmount,
        decimal CapitalExposure, PaperOptionExecutionProposal? OptionProposal);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(SignalEvidence))]
    [JsonSerializable(typeof(RiskEvidence))]
    [JsonSerializable(typeof(IReadOnlyList<string>))]
    private sealed partial class EntryJson : JsonSerializerContext;

    // Only IDs are needed. A single read also covers the first-ever signal for a
    // strategy. Keep writes, uniqueness and retries under the original context.
    private static async Task<(bool Exists, Guid? Strategy, Guid? Version)> LookupAsync(
        TradingDbContext db, Guid id, string code, string version, CancellationToken token) =>
        (await EntryLedger.ReadAsync(db, """
            SELECT EXISTS(SELECT 1 FROM trading.signals WHERE "Id" = $1), s."Id", v."Id"
            FROM (VALUES (1)) AS anchor(n)
            LEFT JOIN trading.strategies s ON s."Code" = $2
            LEFT JOIN trading.strategy_versions v ON v."StrategyId" = s."Id" AND v."Version" = $3
            """, r => (r.GetBoolean(0), r.IsDBNull(1) ? (Guid?)null : r.GetGuid(1),
                r.IsDBNull(2) ? (Guid?)null : r.GetGuid(2)), token, id, code, version)).Single();

    private static async Task<bool> HasRisk(TradingDbContext db, Guid id, CancellationToken token) =>
        (await EntryLedger.ReadAsync(db, """
            SELECT EXISTS (SELECT 1 FROM trading.risk_decisions WHERE "SignalId" = $1)
            """, r => r.GetBoolean(0), token, id)).Single();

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
        var versionId = lookup.Version ?? Guid.NewGuid();
        var strategy = new Strategy(strategyId, signal.StrategyId,
            HumaniseStrategyName(signal.StrategyId), timeProvider.GetUtcNow());
        var version = new StrategyVersion(versionId, strategyId, signal.StrategyVersion,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{signal.StrategyId}:{signal.StrategyVersion}"))), timeProvider.GetUtcNow());

        var reasons = JsonSerializer.Serialize(new SignalEvidence(signal.SupportingReasons, signal.Opportunity,
            signal.IndexConfirmationLevel, signal.InvalidatingReasons, signal.EntryType, signal.RewardToRiskRatio,
            signal.Regime), EntryJson.Default.SignalEvidence);
        var row = new Signal(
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
            reasons);
        if (dbContext.ChangeTracker.HasChanges())
        {
            // An existing caller may have staged other writes in this unit of work.
            if (!lookup.Strategy.HasValue) dbContext.Strategies.Add(strategy);
            if (!lookup.Version.HasValue) dbContext.StrategyVersions.Add(version);
            dbContext.Signals.Add(row);
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }
        // The strategy and version must commit atomically with the signal.
        await EntryLedger.AppendAsync(dbContext, $"""
            WITH new_strategy AS (
                INSERT INTO trading.strategies
                    ("Id","Code","DisplayName","IsEnabled","CreatedAtUtc","UpdatedAtUtc","ConcurrencyToken")
                SELECT {strategy.Id},{strategy.Code},{strategy.DisplayName},{strategy.IsEnabled},
                       {strategy.CreatedAtUtc},{strategy.UpdatedAtUtc},{strategy.ConcurrencyToken}
                WHERE {!lookup.Strategy.HasValue}
            ), new_version AS (
                INSERT INTO trading.strategy_versions ("Id","StrategyId","Version","DefinitionHash","CreatedAtUtc")
                SELECT {version.Id},{version.StrategyId},{version.Version},{version.DefinitionHash},{version.CreatedAtUtc}
                WHERE {!lookup.Version.HasValue}
            )
            INSERT INTO trading.signals
                ("Id","StrategyVersionId","InstrumentId","Direction","ProposedEntry","ProposedStopLoss",
                 "ProposedTarget","Confidence","MarketDataTimestampUtc","ExpiresAtUtc","Fingerprint","ReasonsJson","Status")
            VALUES ({row.Id},{row.StrategyVersionId},{row.InstrumentId},{(int)row.Direction},{row.ProposedEntry},
                    {row.ProposedStopLoss},{row.ProposedTarget},{row.Confidence},{row.MarketDataTimestampUtc},
                    {row.ExpiresAtUtc},{row.Fingerprint},{row.ReasonsJson}::jsonb,{(int)row.Status})
            """, cancellationToken);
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

        var row = new RiskDecision(
            Guid.NewGuid(),
            signalId,
            decision.Approved,
            decision.ApprovedQuantity,
            JsonSerializer.Serialize(decision.RejectionReasons, EntryJson.Default.Options),
            JsonSerializer.Serialize(new RiskEvidence(decision.FinalStopLoss, decision.FinalTarget,
                decision.RiskAmount, decision.CapitalExposure, optionProposal), EntryJson.Default.RiskEvidence),
            timeProvider.GetUtcNow());
        if (dbContext.ChangeTracker.HasChanges())
        {
            dbContext.RiskDecisions.Add(row);
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }
        await EntryLedger.AppendAsync(dbContext, $"""
            INSERT INTO trading.risk_decisions
                ("Id","SignalId","Approved","ApprovedQuantity","ReasonsJson","SnapshotJson","DecidedAtUtc")
            VALUES ({row.Id},{row.SignalId},{row.Approved},{row.ApprovedQuantity},{row.ReasonsJson}::jsonb,
                    {row.SnapshotJson}::jsonb,{row.DecidedAtUtc})
            """, cancellationToken);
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
