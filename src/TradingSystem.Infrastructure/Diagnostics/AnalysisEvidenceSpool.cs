using System.Text.Json;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed record AnalysisEvidenceRecord(Guid Id, string Severity,
    string EventType, string Message, DateTimeOffset OccurredAtUtc, string DetailsJson);

// A private, append-only fallback for diagnostic records, not order commands.
// Azure App Service's HOME is the persistent /home volume. Delete a record only
// after its idempotent database insert has been confirmed.
internal sealed class AnalysisEvidenceSpool(string directory)
{
    internal string Root => directory;
    public bool HasPending => Directory.Exists(directory) &&
        Directory.EnumerateFiles(directory).Any(x => x.EndsWith(".json", StringComparison.Ordinal) ||
            x.EndsWith(".json.pending", StringComparison.Ordinal));

    public async Task AppendAsync(AnalysisEvidenceRecord record, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{record.OccurredAtUtc.UtcTicks:D19}-{record.Id:N}.json");
        if (File.Exists(path)) return;
        var pending = path + ".pending";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
        await using (var file = new FileStream(pending, FileMode.Create,
            FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
        {
            await file.WriteAsync(bytes, token);
            // One explicit durable flush after the complete record. WriteThrough
            // on every buffered write plus two subsequent flushes multiplies
            // remote-volume round trips on the trading/capture path.
            token.ThrowIfCancellationRequested();
            file.Flush(flushToDisk: true);
        }
        File.Move(pending, path, overwrite: false);
    }

    public async Task FlushAsync(Func<AnalysisEvidenceRecord, CancellationToken, Task> persist,
        CancellationToken token)
    {
        if (!Directory.Exists(directory)) return;
        var paths = Directory.EnumerateFiles(directory, "*.json")
            .Order(StringComparer.Ordinal).Take(20).ToArray();
        var corrupt = new List<Exception>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            AnalysisEvidenceRecord record;
            try
            {
                record = JsonSerializer.Deserialize<AnalysisEvidenceRecord>(
                    await File.ReadAllTextAsync(path, token)) ??
                    throw new InvalidDataException("An analysis evidence record is empty.");
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                // Quarantine without deleting, so a damaged first batch cannot
                // permanently starve healthy records queued behind it.
                File.Move(path, path + ".corrupt", overwrite: false);
                corrupt.Add(exception);
                continue;
            }
            await persist(record, token);
            File.Delete(path);
        }
        if (corrupt.Count > 0)
            throw new AggregateException("Corrupt analysis evidence remains on disk for recovery.", corrupt);
    }

    public async Task FlushBatchAsync(Func<IReadOnlyList<AnalysisEvidenceRecord>, CancellationToken, Task> persist,
        CancellationToken token)
    {
        if (!Directory.Exists(directory)) return;
        var rows = new List<AnalysisEvidenceRecord>();
        var accepted = new List<string>();
        var corrupt = new List<Exception>();
        long bytes = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).Take(200))
        {
            token.ThrowIfCancellationRequested();
            var size = new FileInfo(path).Length;
            if (bytes + size > 16L * 1024 * 1024 && rows.Count > 0) break;
            try
            {
                if (size > 16L * 1024 * 1024) throw new InvalidDataException("Evidence record exceeds the bounded batch size.");
                rows.Add(JsonSerializer.Deserialize<AnalysisEvidenceRecord>(await File.ReadAllTextAsync(path, token))
                    ?? throw new InvalidDataException("Evidence record is empty."));
                accepted.Add(path);
                bytes += size;
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                File.Move(path, path + ".corrupt", overwrite: false);
                corrupt.Add(exception);
            }
        }
        if (rows.Count > 0) await persist(rows, token);
        // Never remove a durable row before the complete idempotent batch succeeds.
        foreach (var path in accepted) File.Delete(path);
        if (corrupt.Count > 0) throw new AggregateException("Corrupt evidence retained for recovery.", corrupt);
    }

    public async Task RecoverPendingAsync(CancellationToken token)
    {
        if (!Directory.Exists(directory)) return;
        var corrupt = new List<Exception>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json.pending"))
        {
            try
            {
                _ = JsonSerializer.Deserialize<AnalysisEvidenceRecord>(
                    await File.ReadAllTextAsync(path, token)) ??
                    throw new InvalidDataException("An analysis evidence record is empty.");
                File.Move(path, path[..^".pending".Length], overwrite: false);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                File.Move(path, path + ".corrupt", overwrite: false);
                corrupt.Add(exception);
            }
        }
        if (corrupt.Count > 0)
            throw new AggregateException("Corrupt pending analysis evidence was retained for recovery.", corrupt);
    }
}
