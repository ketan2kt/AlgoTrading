using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class TradingEngineEvidenceRecorder(
    IServiceScopeFactory scopeFactory, TimeProvider clock,
    ILogger<TradingEngineEvidenceRecorder> logger, AnalysisEvidenceSpool? evidenceSpool = null) : BackgroundService
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (string Signature, DateTimeOffset At)> recorded = new();
    private readonly AnalysisEvidenceSpool spool = evidenceSpool ?? new(Path.Combine(
        Environment.GetEnvironmentVariable("HOME") ?? AppContext.BaseDirectory,
        "data", "analysis-evidence"));
    private readonly ConcurrentQueue<AnalysisEvidenceRecord> emergencyQueue = new();
    private readonly Channel<(string Market, string Phase, long Ms, DateTimeOffset At, long StageMs)> slowCycles =
        Channel.CreateBounded<(string, string, long, DateTimeOffset, long)>(256);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var recovery = await EnterCaptureWriteAsync(stoppingToken);
            await spool.RecoverPendingAsync(stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { LogPersistenceFailure(logger, exception); }
        // Input revisions can arrive more often than the old minute diagnostic
        // heartbeat. Drain bounded batches off-loop before they form a backlog.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
        do
        {
            try
            {
                while (slowCycles.Reader.TryRead(out var cycle))
                    await RecordAsync(cycle.Market, "latency", cycle.Phase, "SlowCycle",
                        $"Trading cycle took {cycle.Ms} ms; longest stage {cycle.Phase} took {cycle.StageMs} ms.",
                        cycle.At, new { elapsedMs = cycle.Ms, slowestStageMs = cycle.StageMs }, stoppingToken);
                await spool.FlushBatchAsync(PersistBatchAsync, stoppingToken);
                while (emergencyQueue.TryPeek(out var pending))
                {
                    await PersistAsync(pending, stoppingToken);
                    emergencyQueue.TryDequeue(out _);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { LogPersistenceFailure(logger, exception); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Same threshold and rate limit as the existing latency warnings. A separate
    // stream keeps a slow poll from overwriting the normal engine heartbeat.
    public void RecordSlowCycle(string market, string phase, long elapsedMs, DateTimeOffset atUtc, long stageMs)
    {
        if (!slowCycles.Writer.TryWrite((market, phase, elapsedMs, atUtc, stageMs))) LogLatencyQueueFull(logger);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Daily analysis latency queue full; slow cycle remains in server logs only.")]
    private static partial void LogLatencyQueueFull(ILogger logger);

    internal static bool InRecordingWindow(DateTimeOffset atUtc, string engine, string phase, string status)
    {
        if (status is "Disabled" or "Faulted") return true;
        var local = atUtc.ToOffset(TimeSpan.FromHours(5.5));
        // The final delivery measurement is deliberately sampled one second
        // after the close. This exception affects only that diagnostic event.
        var last = engine == "latency" && phase == "IndexDelivery" && status == "MinuteBoundary"
            ? new TimeOnly(15, 30, 5) : new TimeOnly(15, 30);
        var time = TimeOnly.FromDateTime(local.DateTime);
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            time >= new TimeOnly(9, 0) && time <= last;
    }

    public async Task RecordAsync(string market, string engine, string phase,
        string status, string reason, DateTimeOffset atUtc, object evidence,
        CancellationToken token)
    {
        if (!InRecordingWindow(atUtc, engine, phase, status)) return;
        var key = market + ":" + engine;
        var signature = phase + ":" + status + ":" + reason;
        await using var lane = await EnterCaptureLaneAsync(market, engine, token);
        try
        {
            // Identical polls are represented by one minute heartbeats. Every
            // phase/status/reason change, including recovery, is saved at once.
            if (!recorded.TryGetValue(key, out var prior) ||
                prior.Signature != signature || atUtc - prior.At >= TimeSpan.FromMinutes(1))
            {
                var details = JsonSerializer.Serialize(new
                {
                    schemaVersion = "engine-evidence-v1", market, engine, phase,
                    status, reason, observedAtUtc = atUtc, evidence
                });
                var message = $"{market.ToUpperInvariant()} {phase}: {reason}";
                var record = new AnalysisEvidenceRecord(Guid.NewGuid(),
                    status == "Faulted" ? "Error" : "Information",
                    $"EngineEvidence.{market}.{engine}",
                    message[..Math.Min(2000, message.Length)], atUtc, details);
                try { await spool.AppendAsync(record, token); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LogSpoolFailure(logger, record.Id, exception);
                    // Keep DB retries off the trading loop. This emergency
                    // queue is not restart-durable; the critical log says so.
                    emergencyQueue.Enqueue(record);
                }
                recorded[key] = (signature, atUtc);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogPersistenceFailure(logger, exception);
        }
    }

    private async Task PersistBatchAsync(IReadOnlyList<AnalysisEvidenceRecord> records, CancellationToken token)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var ids = records.Select(x => x.Id).ToArray();
        var existing = await db.SystemEvents.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => x.Id).ToHashSetAsync(token);
        db.SystemEvents.AddRange(records.Where(x => !existing.Contains(x.Id)).Select(record =>
            new SystemEvent(record.Id, record.Severity, record.EventType, record.Message,
                record.OccurredAtUtc, record.DetailsJson)));
        await db.SaveChangesAsync(token);
    }

    private async Task PersistAsync(AnalysisEvidenceRecord record, CancellationToken token)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        if (await db.SystemEvents.AsNoTracking().AnyAsync(value => value.Id == record.Id, token)) return;
        db.SystemEvents.Add(new SystemEvent(record.Id, record.Severity, record.EventType,
            record.Message, record.OccurredAtUtc, record.DetailsJson));
        await db.SaveChangesAsync(token);
    }

    public static object FailureEvidence(Exception exception)
    {
        var cause = exception.GetBaseException();
        var category = cause switch
        {
            DbUpdateConcurrencyException => "OptimisticConcurrency",
            InvalidOperationException when cause.Message.Contains("could not be translated", StringComparison.Ordinal) => "QueryTranslation",
            InvalidOperationException when cause.Message.Contains("second operation", StringComparison.OrdinalIgnoreCase) => "ConcurrentDbContextUse",
            InvalidOperationException when cause.Message.Contains("cannot be tracked", StringComparison.OrdinalIgnoreCase) => "DuplicateTrackedEntity",
            InvalidOperationException when cause.Message.Contains("append-only", StringComparison.OrdinalIgnoreCase) => "AppendOnlyMutation",
            InvalidOperationException when cause.Message.Contains("already closed", StringComparison.OrdinalIgnoreCase) => "ClosedPositionMutation",
            _ => "Unclassified"
        };
        // Exception messages/SQL/paths can contain credentials or customer data.
        // Persist only types and application method names with source line numbers.
        var frames = new StackTrace(cause, true).GetFrames()
            .Where(frame => frame.GetMethod()?.DeclaringType?.FullName?.StartsWith("TradingSystem.", StringComparison.Ordinal) == true)
            .Take(12).Select(frame => new { method = frame.GetMethod()!.DeclaringType!.FullName + "." + frame.GetMethod()!.Name,
                line = frame.GetFileLineNumber() }).ToArray();
        return new { exceptionType = cause.GetType().FullName,
            outerExceptionType = exception.GetType().FullName,
            sqlState = (cause as PostgresException)?.SqlState, category, frames };
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var lane in captureLanes.Values) lane.Dispose();
        captureAdmission.Dispose();
        captureReaderGate.Dispose();
        gate.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Analysis evidence spool failed for {EventId}; attempting database storage.")]
    private static partial void LogSpoolFailure(ILogger logger, Guid eventId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Analysis evidence persistence is degraded; pending disk records will be retried.")]
    private static partial void LogPersistenceFailure(ILogger logger, Exception exception);
}
