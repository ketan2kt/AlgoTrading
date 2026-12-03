using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.Execution;

// Reuse validated immutable inputs after a process replacement or time limit.
// No partial comparison is presented as a completed or financially verified run.
internal sealed class FileHistoricalReplayInputCheckpointStore(string? directory = null) : IHistoricalReplayInputCheckpointStore
{
    private readonly string root = directory ?? Path.Combine(Environment.GetEnvironmentVariable("HOME") ??
        AppContext.BaseDirectory, "data", "historical-replay", "input-checkpoints");
    private const long MaximumBytes = 64L * 1024 * 1024;
    private sealed record Saved(string Identity, HistoricalReplayArchiveSlice Slice,
        HistoricalQuotePathReference Quotes, HistoricalObservedInputPathReference Observed);

    public async Task<HistoricalReplayArchiveSlice?> ReadAsync(string identity, CancellationToken token)
    {
        var pointer = Path.Combine(root, Key(identity) + ".checkpoint");
        if (!File.Exists(pointer)) return null;
        var info = new FileInfo(pointer);
        if (info.LinkTarget is not null || info.Length != 64) throw new InvalidDataException("Invalid replay checkpoint pointer.");
        var id = await File.ReadAllTextAsync(pointer, token);
        if (id.Any(x => x is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid replay checkpoint identity.");
        var path = Path.Combine(root, id + ".checkpoint.gz");
        var data = new FileInfo(path);
        if (!data.Exists || data.LinkTarget is not null || data.Length > MaximumBytes)
            throw new InvalidDataException("Replay checkpoint is missing or oversized.");
        await using var file = File.OpenRead(path);
        if (Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != id)
            throw new InvalidDataException("Replay checkpoint checksum differs.");
        file.Position = 0;
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var bounded = new HistoricalBoundedReadStream(gzip, MaximumBytes);
        var saved = await JsonSerializer.DeserializeAsync<Saved>(bounded, cancellationToken: token)
            ?? throw new InvalidDataException("Replay checkpoint is empty.");
        if (saved.Identity != identity || saved.Slice.Session.Quotes.Count != 0 || saved.Slice.Session.ObservedInputFrames.Count != 0)
            throw new InvalidDataException("Replay checkpoint inputs conflict.");
        var quotes = await FileHistoricalReplayQuotePath.OpenAsync(Path.Combine(root, "quotes"), saved.Quotes, token);
        var observed = await FileHistoricalObservedInputPath.OpenAsync(Path.Combine(root, "observed"), saved.Observed, token);
        return saved.Slice with { Session = saved.Slice.Session with { Quotes = quotes, ObservedInputFrames = observed } };
    }

    public async Task SaveAsync(string identity, HistoricalReplayArchiveSlice slice, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        var quotes = await FileHistoricalReplayQuotePath.FreezeAsync(Path.Combine(root, "quotes"), slice.Session.Quotes, token);
        var observed = await FileHistoricalObservedInputPath.FreezeAsync(Path.Combine(root, "observed"), slice.Session.ObservedInputFrames, token);
        var metadata = new Saved(identity, slice with { Session = slice.Session with { Quotes = [], ObservedInputFrames = [] } },
            quotes.Reference, observed.Reference);
        var pending = Path.Combine(root, Guid.NewGuid().ToString("N") + ".pending");
        var pendingPointer = pending + ".pointer";
        try
        {
            await using (var file = File.Create(pending))
            {
                await using (var gzip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                using (var bounded = new HistoricalBoundedWriteStream(gzip, MaximumBytes))
                    await JsonSerializer.SerializeAsync(bounded, metadata, cancellationToken: token);
                file.Flush(flushToDisk: true);
            }
            if (new FileInfo(pending).Length > MaximumBytes) throw new InvalidDataException("Replay checkpoint metadata exceeds capacity.");
            string id;
            await using (var file = File.OpenRead(pending)) id = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
            var final = Path.Combine(root, id + ".checkpoint.gz");
            token.ThrowIfCancellationRequested();
            if (!File.Exists(final)) File.Move(pending, final);
            await using (var file = File.Create(pendingPointer))
            {
                await file.WriteAsync(Encoding.ASCII.GetBytes(id), token);
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pendingPointer, Path.Combine(root, Key(identity) + ".checkpoint"), overwrite: true);
        }
        finally { File.Delete(pending); File.Delete(pendingPointer); }
    }

    private static string Key(string identity) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
}
