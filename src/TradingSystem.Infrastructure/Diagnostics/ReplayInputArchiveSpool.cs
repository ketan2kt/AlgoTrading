using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed class ReplayInputArchiveSpool(string directory)
{
    public async Task AppendBatchAsync(IReadOnlyList<AnalysisEvidenceRecord> records, CancellationToken token)
    {
        foreach (var group in records.Where(x => x.EventType.StartsWith("ReplayInput.", StringComparison.Ordinal))
                     .GroupBy(x => DateOnly.FromDateTime(x.OccurredAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime)))
        {
            var ordered = group.OrderBy(x => x.Id).ToArray();
            var batch = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join("/", ordered.Select(x => x.Id.ToString("N"))))))[..32].ToLowerInvariant();
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, group.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-" + batch + ".ndjson.gz");
            if (File.Exists(path)) continue;
            var pending = path + ".pending";
            await using (var output = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None,
                             65536, FileOptions.WriteThrough))
            {
                await using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                await using (var writer = new StreamWriter(gzip, new UTF8Encoding(false), leaveOpen: true))
                    foreach (var row in ordered) await writer.WriteLineAsync(row.DetailsJson.AsMemory(), token);
                await output.FlushAsync(token);
                output.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: false);
        }
    }
}
