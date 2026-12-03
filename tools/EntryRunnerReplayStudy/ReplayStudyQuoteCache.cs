using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingSystem.Application.Execution;

// Offline input cache, never a cache of strategy decisions or fills. Content keys
// include every source shard and selector; different policy binaries can reuse
// the same immutable observations without re-parsing all three markets' archives.
internal static class ReplayStudyQuoteCache
{
    internal sealed record Receipt(string Key, bool Hit, double FingerprintSeconds,
        double ReadSeconds, int Quotes);
    internal static Receipt? LastReceipt { get; private set; }
    private const string Version = "replay-study-quotes-v2-shared-projection";

    internal static HistoricalReplayQuote[] Read(string directory, string date,
        string prefix, string underlying, IReadOnlySet<string>? selectedSymbols,
        Func<HistoricalReplayQuote[]> load)
    {
        var watch = Stopwatch.StartNew();
        var files = Directory.GetFiles(directory, date + "-*.ndjson.gz").Order(StringComparer.Ordinal).ToArray();
        var fingerprint = Fingerprint(files, prefix, underlying, selectedSymbols);
        var fingerprintSeconds = watch.Elapsed.TotalSeconds;
        var root = Path.Combine(Path.GetFullPath(directory), ".replay-study-cache");
        Directory.CreateDirectory(root);
        if (new DirectoryInfo(root).LinkTarget is not null)
            throw new InvalidDataException("Linked replay cache is not supported.");
        using var lease = new CacheLease(root, fingerprint);
        var path = Path.Combine(root, fingerprint + ".json.gz");
        var hashPath = path + ".sha256";
        if (new FileInfo(path).LinkTarget is not null || new FileInfo(hashPath).LinkTarget is not null)
            throw new InvalidDataException("Linked replay cache file is not supported.");
        watch.Restart();
        if (File.Exists(path) && File.Exists(hashPath))
        {
            try
            {
                // Immutable-key readers may overlap atomic publication by another
                // offline process. Keep the opened generation readable on Windows.
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var hashFile = new FileStream(hashPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var hashReader = new StreamReader(hashFile);
                var expected = hashReader.ReadToEnd();
                if (Convert.ToHexString(SHA256.HashData(file)) == expected)
                {
                    file.Position = 0;
                    using var zip = new GZipStream(file, CompressionMode.Decompress);
                    var cached = JsonSerializer.Deserialize<HistoricalReplayQuote[]>(zip)
                        ?? throw new InvalidDataException("Empty replay cache.");
                    VerifyUnchangedSource();
                    LastReceipt = new(fingerprint, true, fingerprintSeconds, watch.Elapsed.TotalSeconds, cached.Length);
                    return cached;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            { /* Rebuild from authoritative shards, never use damaged observations. */ }
        }
        var quotes = load(); // Any source parse failure propagates; no partial cache.
        VerifyUnchangedSource();
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        var pendingHash = pending + ".sha256";
        try
        {
            using (var file = File.Create(pending))
            using (var zip = new GZipStream(file, CompressionLevel.Fastest))
                JsonSerializer.Serialize(zip, quotes);
            using (var file = File.OpenRead(pending))
                File.WriteAllText(pendingHash, Convert.ToHexString(SHA256.HashData(file)));
            File.Move(pending, path, overwrite: true);
            File.Move(pendingHash, hashPath, overwrite: true);
        }
        finally { File.Delete(pending); File.Delete(pendingHash); }
        LastReceipt = new(fingerprint, false, fingerprintSeconds, watch.Elapsed.TotalSeconds, quotes.Length);
        return quotes;

        void VerifyUnchangedSource()
        {
            if (Fingerprint(Directory.GetFiles(directory, date + "-*.ndjson.gz").Order(StringComparer.Ordinal).ToArray(),
                    prefix, underlying, selectedSymbols) != fingerprint)
                throw new IOException("Replay input changed during preparation; retry after capture finishes.");
        }
    }

    private static string Fingerprint(string[] files, string prefix, string underlying,
        IReadOnlySet<string>? selectedSymbols)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
        Add(Version); Add(prefix); Add(underlying);
        Add(JsonSerializer.Serialize(selectedSymbols?.Order(StringComparer.Ordinal).ToArray()));
        foreach (var path in files)
        {
            if (new FileInfo(path).LinkTarget is not null)
                throw new InvalidDataException("Linked quote shard is not supported.");
            Add(Path.GetFileName(path));
            using var file = File.OpenRead(path);
            Add(Convert.ToHexString(SHA256.HashData(file)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // One publisher per content key across study processes. A process crash
    // releases the OS mutex; the next reader validates any interrupted files.
    private sealed class CacheLease : IDisposable
    {
        private readonly Mutex mutex;
        public CacheLease(string directory, string fingerprint)
        {
            var canonical = OperatingSystem.IsWindows() ? directory.ToUpperInvariant() : directory;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical + "|" + fingerprint)));
            mutex = new Mutex(false, "SarthicoReplayStudy_" + key);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Another replay process is preparing this input; retry after it completes.");
            }
            catch (AbandonedMutexException) { /* We own the abandoned mutex; validate/rebuild below. */ }
            catch { mutex.Dispose(); throw; }
        }
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }
}
