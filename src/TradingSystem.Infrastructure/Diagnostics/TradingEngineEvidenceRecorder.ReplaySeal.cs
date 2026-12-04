using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Execution;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class TradingEngineEvidenceRecorder
{
    private readonly HashSet<string> sealedReplayStreams = new(StringComparer.Ordinal);
    private readonly HashSet<DateOnly> auditedReplayDays = [];

    private async Task AuditReplayInputsOnceAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var local = now.ToOffset(TimeSpan.FromHours(5.5));
        var date = DateOnly.FromDateTime(local.DateTime);
        if (TimeOnly.FromDateTime(local.DateTime) < new TimeOnly(15, 40) || auditedReplayDays.Contains(date) ||
            spool.HasPending || !sealedReplayStreams.Any(x => x.StartsWith(date.ToString("yyyy-MM-dd/", CultureInfo.InvariantCulture), StringComparison.Ordinal))) return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var audit = await scope.ServiceProvider.GetRequiredService<IReplayObservedInputStore>().AuditAsync(date, "all", token);
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        foreach (var market in audit.Markets)
            db.SystemEvents.Add(new SystemEvent(Guid.NewGuid(), market.InputIntegrity.CompleteInputJournal ? "Information" : "Warning",
                "ReplayInputAudit." + market.Market,
                market.InputIntegrity.CompleteInputJournal ? "Observed input journal is sealed; strategy/fill parity is a separate check." :
                    "Observed input journal needs attention; inspect the per-market audit.", now, JsonSerializer.Serialize(market)));
        await db.SaveChangesAsync(token);
        auditedReplayDays.Add(date);
    }

    internal async Task SealReplayInputsAsync(CancellationToken token)
    {
        var at = clock.GetUtcNow();
        var local = at.ToOffset(TimeSpan.FromHours(5.5));
        if (TimeOnly.FromDateTime(local.DateTime) < new TimeOnly(15, 40)) return;
        var date = DateOnly.FromDateTime(local.DateTime);
        await using var sealing = await EnterCaptureWriteAsync(token);
        {
            // A pending durable writer may finish after the seal was requested.
            // Timestamp the exclusive snapshot, not the earlier queue arrival.
            at = clock.GetUtcNow();
            if (DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(5.5)).DateTime) != date) return;
            var prefix = date.ToString("yyyy-MM-dd/", CultureInfo.InvariantCulture);
            var recovered = await new ReplayInputTailStore(Path.Combine(spool.Root, "input-tails")).ReadAsync(date, token);
            var groups = recovered.GroupBy(x => (x.Market, x.Engine)).ToArray();
            foreach (var group in groups)
            {
                var key = prefix + group.Key.Market + "/" + group.Key.Engine + "/" +
                    string.Join("/", group.OrderBy(x => x.Head.Series, StringComparer.Ordinal).ThenBy(x => x.Head.Epoch).Select(x => x.Head.Hash));
                if (sealedReplayStreams.Contains(key)) continue;
                var seal = new ReplayInputSessionSeal(date, group.Key.Market, group.Key.Engine, at,
                    group.Select(x => x.Head).OrderBy(x => x.Series, StringComparer.Ordinal).ThenBy(x => x.Epoch).ToArray());
                var tape = new ReplayInputTape();
                var frame = tape.Prepare(group.Key.Market, group.Key.Engine, "session-seal", "System", at,
                    [new("seal", JsonSerializer.Serialize(seal))]);
                await spool.AppendAsync(new(Guid.NewGuid(), "Information", $"ReplayInput.{group.Key.Market}.{group.Key.Engine}",
                    "End-of-capture input heads", at, JsonSerializer.Serialize(frame)), token);
                // Includes surviving prior-process epochs; missing references
                // still fail the normal chain audit rather than being waived.
                sealedReplayStreams.Add(key);
                auditedReplayDays.Remove(date);
            }
        }
    }
}
