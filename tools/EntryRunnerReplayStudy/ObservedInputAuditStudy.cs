using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using TradingSystem.Application.Execution;

internal static class ObservedInputAuditStudy
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static void Run(string input, string output)
    {
        if (File.Exists(output)) throw new IOException("Refusing to overwrite an observed-input audit.");
        var watch = Stopwatch.StartNew();
        var frames = new List<ReplayInputFrame>();
        var files = Directory.Exists(input) ? Directory.EnumerateFiles(input, "*.ndjson*").Order(StringComparer.Ordinal).ToArray() : [input];
        foreach (var path in files)
        {
            using var raw = File.OpenRead(path);
            using var zip = path.EndsWith(".gz", StringComparison.Ordinal) ? new GZipStream(raw, CompressionMode.Decompress) : null;
            using var reader = new StreamReader(zip is null ? raw : zip);
            while (reader.ReadLine() is { } line)
            {
                if (frames.Count >= 300000 || line.Length > 8 * 1024 * 1024)
                    throw new InvalidDataException("Observed input audit bound exceeded.");
                frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(line) ?? throw new InvalidDataException("Empty observed frame."));
            }
        }
        var loadMs = watch.ElapsedMilliseconds;
        var results = new List<object>();
        foreach (var market in new[] { "nifty", "sensex", "bank-nifty" })
        {
            var selected = frames.Where(x => x.Market == market).ToArray();
            var result = ReplayObservedInputReader.Audit(selected);
            results.Add(new { market, frames = selected.Length, result });
            Console.WriteLine($"{market}: {result.VerifiedObservations} linked observations; {result.UnsupportedObservations} unsupported; {result.ObservedClockGaps.Count} observed clock gaps; sealed={result.SealedInputTails}.");
        }
        var auditMs = watch.ElapsedMilliseconds - loadMs;
        using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(target, new { version = ReplayInputTape.Version, loadMs, auditMs, results,
            scope = "Input/version/clock integrity only; recorded outcomes are audit references, not seeded entries. This is not financial or full-policy parity." },
            JsonOptions);
        Console.WriteLine($"Input load {loadMs}ms; all-market integrity audit {auditMs}ms.");
    }
}
