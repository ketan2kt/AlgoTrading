using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.Diagnostics;

// Durable per-epoch tail receipts, independent of process memory and DB flush.
// Written BEFORE the frame: a failed append stays an explicit missing reference,
// never a falsely complete earlier tail. The reader still verifies every chain.
internal sealed class ReplayInputTailStore(string directory)
{
    internal sealed record Tail(string Market, string Engine, ReplayInputReference Head);

    public async Task SaveAsync(ReplayInputFrame frame, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var date = DateOnly.FromDateTime(frame.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            frame.Market + "/" + frame.Engine + "/" + frame.Series + "/" + frame.Epoch.ToString("N"))));
        var path = Path.Combine(directory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-" + key + ".json");
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            var tail = new Tail(frame.Market, frame.Engine, new(frame.Series, frame.Epoch, frame.Sequence,
                frame.Hash, frame.Source, frame.ObservedAtUtc));
            await using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(file, tail, cancellationToken: token);
                // Preserve durable-before-rename ordering with one disk flush,
                // rather than WriteThrough per chunk plus duplicate flushes.
                token.ThrowIfCancellationRequested();
                file.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    public async Task<IReadOnlyList<Tail>> ReadAsync(DateOnly date, CancellationToken token)
    {
        if (!Directory.Exists(directory)) return [];
        var paths = Directory.EnumerateFiles(directory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-*.json")
            .Take(4097).ToArray();
        if (paths.Length > 4096) throw new InvalidDataException("Input epoch tail bound reached.");
        var tails = new List<Tail>();
        foreach (var path in paths)
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is not null || file.Length > 16384) throw new InvalidDataException("Invalid input tail receipt.");
            var tail = JsonSerializer.Deserialize<Tail>(await File.ReadAllTextAsync(path, token))
                ?? throw new InvalidDataException("Missing input tail receipt.");
            if (tail.Head.Sequence < 1 || tail.Head.Epoch == Guid.Empty || tail.Head.Hash.Length != 64 ||
                DateOnly.FromDateTime(tail.Head.ObservedAtUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime) != date)
                throw new InvalidDataException("Invalid input tail identity.");
            tails.Add(tail);
        }
        return tails;
    }
}
