using System.Collections;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.Execution;

// Immutable, lazy journal paths keep a month of frozen input deltas off the
// website heap. One market/day is reconstructed at a time by the pure reader.
internal sealed class FileHistoricalObservedInputPath(string path, HistoricalObservedInputPathReference reference)
    : IHistoricalObservedInputPath
{
    private readonly string filePath = path;
    private const long ExpandedLimit = 256L * 1024 * 1024;
    private const long CompressedLimit = 128L * 1024 * 1024;
    public HistoricalObservedInputPathReference Reference { get; } = reference;
    public int Count => Reference.Count;
    public ReplayInputFrame this[int index] => index >= 0 && index < Count ? this.Skip(index).First() : throw new ArgumentOutOfRangeException(nameof(index));
    public IEnumerator<ReplayInputFrame> GetEnumerator() => Read().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal static async Task<FileHistoricalObservedInputPath> OpenAsync(string root,
        HistoricalObservedInputPathReference reference, CancellationToken token)
    {
        if (reference.Id.Length != 64 || reference.Id.Any(x => x is not (>= '0' and <= '9' or >= 'A' and <= 'F')) ||
            reference.Count is < 0 or > 100000) throw new InvalidDataException("Invalid frozen journal identity.");
        var path = Path.Combine(root, reference.Id + ".inputs.gz");
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length > CompressedLimit)
            throw new InvalidDataException("Frozen input journal is missing or oversized.");
        await using var file = File.OpenRead(path);
        if (Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != reference.Id)
            throw new InvalidDataException("Frozen input journal checksum differs.");
        return new(path, reference);
    }

    internal static async Task<FileHistoricalObservedInputPath> FreezeAsync(string root,
        IReadOnlyList<ReplayInputFrame> frames, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        if (frames is FileHistoricalObservedInputPath existing)
        {
            var destination = Path.Combine(root, existing.Reference.Id + ".inputs.gz");
            if (!File.Exists(destination))
            {
                var copy = destination + "." + Guid.NewGuid().ToString("N") + ".pending";
                try
                {
                    await using (var source = File.OpenRead(existing.filePath))
                    await using (var target = File.Create(copy))
                        await source.CopyToAsync(target, token);
                    Publish(copy, destination);
                }
                finally { if (File.Exists(copy)) File.Delete(copy); }
            }
            return await OpenAsync(root, existing.Reference, token);
        }
        if (frames.Count > 100000) throw new InvalidDataException("Frozen input journal frame bound exceeded.");
        var pending = Path.Combine(root, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            await using (var file = File.Create(pending))
            {
                await using (var zip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                await using (var writer = new StreamWriter(zip))
                {
                    writer.NewLine = "\n";
                    long bytes = 0;
                    foreach (var frame in frames)
                    {
                        token.ThrowIfCancellationRequested();
                        var line = JsonSerializer.Serialize(frame);
                        if (line.Length > 8 * 1024 * 1024 || (bytes += System.Text.Encoding.UTF8.GetByteCount(line) + 1L) > ExpandedLimit)
                            throw new InvalidDataException("Frozen input journal expanded bound exceeded.");
                        await writer.WriteLineAsync(line.AsMemory(), token);
                    }
                }
                file.Flush(flushToDisk: true);
            }
            if (new FileInfo(pending).Length > CompressedLimit) throw new InvalidDataException("Frozen journal compressed bound exceeded.");
            string id;
            await using (var file = File.OpenRead(pending)) id = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
            var final = Path.Combine(root, id + ".inputs.gz");
            if (!File.Exists(final)) Publish(pending, final);
            return await OpenAsync(root, new(id, frames.Count), token);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    private IEnumerable<ReplayInputFrame> Read()
    {
        using var file = File.OpenRead(filePath);
        using var zip = new GZipStream(file, CompressionMode.Decompress);
        using var bounded = new HistoricalBoundedReadStream(zip, ExpandedLimit);
        using var reader = new StreamReader(bounded);
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (++count > Count || line.Length > 8 * 1024 * 1024) throw new InvalidDataException("Frozen journal count or line bound differs.");
            yield return JsonSerializer.Deserialize<ReplayInputFrame>(line) ?? throw new InvalidDataException("Empty frozen journal frame.");
        }
        if (count != Count) throw new InvalidDataException("Frozen journal tail is missing.");
    }

    private static void Publish(string pending, string destination)
    {
        try { File.Move(pending, destination, overwrite: false); }
        catch (IOException) when (File.Exists(destination)) { /* The immutable target is checksum-verified before returning. */ }
    }
}
