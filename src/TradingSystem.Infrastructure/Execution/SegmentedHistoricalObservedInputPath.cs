using System.Collections;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.Execution;

// Independent checksummed chunks bound decompression and random-access cost.
// A manifest is published only after every chunk is durable. A cancelled or
// interrupted writer cannot expose a partial path; retry reuses immutable chunks.
internal sealed class SegmentedHistoricalObservedInputPath : IHistoricalObservedInputPath
{
    internal const int MaximumFrames = 500000;
    internal const long MaximumBytes = 1024L * 1024 * 1024;
    internal const int ChunkFrames = 2048;
    internal const int ChunkBytes = 16 * 1024 * 1024;
    internal const int LineBytes = 8 * 1024 * 1024;
    private const int MaximumManifestBytes = 1024 * 1024;
    private readonly string root;
    private readonly Chunk[] chunks;
    private readonly int[] ends;
    private readonly Dictionary<int, ReplayInputFrame[]> cache = [];
    private readonly Queue<int> cached = new();
    private readonly object gate = new();
    private sealed record Chunk(string Id, int Count, long Bytes);
    private sealed record Manifest(int Version, int Count, long Bytes, Chunk[] Chunks);
    public HistoricalObservedInputPathReference Reference { get; }
    public int Count => Reference.Count;

    private SegmentedHistoricalObservedInputPath(string root, HistoricalObservedInputPathReference reference, Chunk[] chunks)
    {
        this.root = root;
        Reference = reference;
        this.chunks = chunks;
        ends = new int[chunks.Length];
        var count = 0;
        for (var i = 0; i < chunks.Length; i++) ends[i] = count += chunks[i].Count;
    }

    public ReplayInputFrame this[int index]
    {
        get
        {
            if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
            var chunk = Array.BinarySearch(ends, index + 1);
            if (chunk < 0) chunk = ~chunk;
            lock (gate)
            {
                if (!cache.TryGetValue(chunk, out var frames))
                {
                    frames = ReadChunk(chunk).ToArray();
                    // At most two bounded chunks, never a full day, stay decoded.
                    if (cached.Count == 2) cache.Remove(cached.Dequeue());
                    cache.Add(chunk, frames);
                    cached.Enqueue(chunk);
                }
                return frames[index - (chunk == 0 ? 0 : ends[chunk - 1])];
            }
        }
    }

    public IEnumerator<ReplayInputFrame> GetEnumerator()
    {
        for (var i = 0; i < chunks.Length; i++)
            foreach (var frame in ReadChunk(i)) yield return frame;
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private IEnumerable<ReplayInputFrame> ReadChunk(int index)
    {
        var chunk = chunks[index];
        using var file = File.OpenRead(Path.Combine(root, chunk.Id + ".input-chunk.gz"));
        if (Convert.ToHexString(SHA256.HashData(file)) != chunk.Id)
            throw new InvalidDataException("Frozen journal chunk checksum differs.");
        file.Position = 0;
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var bounded = new HistoricalBoundedReadStream(gzip, chunk.Bytes);
        using var reader = new StreamReader(bounded);
        var count = 0;
        long bytes = 0;
        while (reader.ReadLine() is { } line)
        {
            bytes += Encoding.UTF8.GetByteCount(line) + 1L;
            if (++count > chunk.Count || line.Length > LineBytes || bytes > chunk.Bytes)
                throw new InvalidDataException("Frozen journal chunk count or size differs.");
            yield return JsonSerializer.Deserialize<ReplayInputFrame>(line) ?? throw new InvalidDataException("Empty frozen input.");
        }
        if (count != chunk.Count || bytes != chunk.Bytes)
            throw new InvalidDataException("Frozen journal chunk tail is missing.");
    }

    internal static async Task<SegmentedHistoricalObservedInputPath> OpenAsync(string root,
        HistoricalObservedInputPathReference reference, CancellationToken token)
    {
        ValidateId(reference.Id);
        if (reference.Format != 2 || reference.Count is < 0 or > MaximumFrames)
            throw new InvalidDataException("Invalid segmented journal identity.");
        var path = Path.Combine(root, reference.Id + ".inputs-manifest");
        CheckFile(path, MaximumManifestBytes);
        await using var file = File.OpenRead(path);
        if (Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != reference.Id)
            throw new InvalidDataException("Frozen journal manifest checksum differs.");
        file.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync<Manifest>(file, cancellationToken: token)
            ?? throw new InvalidDataException("Empty journal manifest.");
        if (manifest.Version != 2 || manifest.Chunks is null || manifest.Count != reference.Count || manifest.Bytes > MaximumBytes || manifest.Bytes < 0 ||
            manifest.Chunks.Length > MaximumFrames || manifest.Chunks.Any(x => x is null) || manifest.Chunks.Sum(x => (long)x.Count) != reference.Count ||
            manifest.Chunks.Sum(x => x.Bytes) != manifest.Bytes)
            throw new InvalidDataException("Frozen journal manifest bounds differ.");
        foreach (var chunk in manifest.Chunks)
        {
            ValidateId(chunk.Id);
            if (chunk.Count is < 1 or > ChunkFrames || chunk.Bytes is < 1 or > ChunkBytes)
                throw new InvalidDataException("Invalid frozen journal chunk bounds.");
            CheckFile(Path.Combine(root, chunk.Id + ".input-chunk.gz"), ChunkBytes + 65536L);
        }
        return new(root, reference, manifest.Chunks);
    }

    internal static async Task<SegmentedHistoricalObservedInputPath> FreezeAsync(string root,
        IAsyncEnumerable<ReplayInputFrame> frames, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        var chunks = new List<Chunk>();
        // Buffer serialized bytes only up to one chunk, not every market/day.
        using var buffer = new MemoryStream();
        var count = 0;
        var chunkCount = 0;
        long bytes = 0;
        await foreach (var frame in frames.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            var line = JsonSerializer.SerializeToUtf8Bytes(frame);
            if (line.Length > LineBytes || ++count > MaximumFrames || (bytes += line.Length + 1L) > MaximumBytes)
                throw new InvalidDataException("Observed journal capacity exceeded; no partial path was certified.");
            if (chunkCount > 0 && (chunkCount == ChunkFrames || buffer.Length + line.Length + 1 > ChunkBytes))
                await FlushChunkAsync();
            buffer.Write(line);
            buffer.WriteByte((byte)'\n');
            chunkCount++;
        }
        if (chunkCount > 0) await FlushChunkAsync();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new Manifest(2, count, bytes, chunks.ToArray()));
        var id = Convert.ToHexString(SHA256.HashData(manifest));
        await PublishAsync(root, id + ".inputs-manifest", manifest, token);
        return await OpenAsync(root, new(id, count) { Format = 2 }, token);

        async Task FlushChunkAsync()
        {
            using var compressed = new MemoryStream();
            using (var zip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(buffer.GetBuffer(), 0, checked((int)buffer.Length));
            var data = compressed.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(data));
            await PublishAsync(root, hash + ".input-chunk.gz", data, token);
            chunks.Add(new(hash, chunkCount, buffer.Length));
            buffer.SetLength(0);
            chunkCount = 0;
        }
    }

    internal async Task<SegmentedHistoricalObservedInputPath> CopyAsync(string destination, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        if (Path.GetFullPath(destination) == Path.GetFullPath(root)) return await OpenAsync(destination, Reference, token);
        foreach (var name in chunks.Select(x => x.Id + ".input-chunk.gz").Append(Reference.Id + ".inputs-manifest"))
        {
            var source = Path.Combine(root, name);
            // Small bounded chunks; never load a complete day just to copy it.
            var data = await File.ReadAllBytesAsync(source, token);
            var hash = name[..64];
            if (Convert.ToHexString(SHA256.HashData(data)) != hash) throw new InvalidDataException("Frozen journal copy checksum differs.");
            await PublishAsync(destination, name, data, token);
        }
        return await OpenAsync(destination, Reference, token);
    }

    private static async Task PublishAsync(string root, string name, byte[] bytes, CancellationToken token)
    {
        var final = Path.Combine(root, name);
        if (File.Exists(final))
        {
            await VerifyExistingAsync();
            return;
        }
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
        if (drive.IsReady && drive.AvailableFreeSpace < bytes.Length + 1024L * 1024 * 1024)
            throw new IOException("Replay freeze paused to preserve recording disk reserve; no partial path was published.");
        var pending = final + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            await using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, useAsync: true))
            {
                await file.WriteAsync(bytes, token);
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            try { File.Move(pending, final, overwrite: false); }
            catch (IOException) when (File.Exists(final))
            {
                await VerifyExistingAsync();
            }
        }
        finally { File.Delete(pending); }

        async Task VerifyExistingAsync()
        {
            CheckFile(final, Math.Max(bytes.Length, 1));
            await using var existing = File.OpenRead(final);
            if (Convert.ToHexString(await SHA256.HashDataAsync(existing, token)) != name[..64])
                throw new InvalidDataException("Existing immutable journal checksum differs.");
        }
    }

    private static void ValidateId(string id)
    {
        if (id.Length != 64 || id.Any(x => x is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Invalid frozen journal hash.");
    }
    private static void CheckFile(string path, long limit)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Length > limit)
            throw new InvalidDataException("Frozen journal file is missing, linked or oversized.");
    }
}
