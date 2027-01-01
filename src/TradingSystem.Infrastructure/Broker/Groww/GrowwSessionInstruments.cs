using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.Broker.Groww;

// Only the synchronizer's filtered public metadata, never quotes or account data.
// A hit still needs an exact server validator and the normal DB reconciliation.
internal sealed class GrowwSessionInstruments(string? homeDirectory, IDataProtectionProvider? protection)
{
    internal sealed record Snapshot(string Url, string Tag, int Count, GrowwInstrumentRecord[] Rows)
    {
        internal bool Usable(string url) => Url == url && Count >= Rows.Length &&
            EntityTagHeaderValue.TryParse(Tag, out var tag) && !tag.IsWeak && tag.Tag != "*" &&
            Rows.Count(r => r is { Exchange: "NSE", TradingSymbol: "NIFTY", InstrumentType: "IDX" }) == 1 &&
            Rows.Count(r => r is { Exchange: "BSE", TradingSymbol: "SENSEX", InstrumentType: "IDX" }) == 1;
    }

    private const int MaxBytes = 8 * 1024 * 1024;
    private readonly string? path = string.IsNullOrWhiteSpace(homeDirectory) || protection == null
        ? null : Path.Combine(homeDirectory, "data", "groww-instruments.v1");
    private IDataProtector For(DateOnly day) => protection!.CreateProtector(
        "Sarthico.Groww.Instruments.v1." + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture));

    internal async Task<Snapshot?> ReadAsync(DateOnly day, string url, CancellationToken token)
    {
        if (path == null) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, budget.Token);
            var saved = JsonSerializer.Deserialize<Snapshot>(For(day).Unprotect(bytes));
            return saved != null && saved.Usable(url) ? saved : null;
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    internal async Task StoreAsync(DateOnly day, Snapshot saved, CancellationToken token)
    {
        if (path == null || !saved.Usable(saved.Url)) return;
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var bytes = For(day).Protect(JsonSerializer.SerializeToUtf8Bytes(saved));
            if (bytes.Length > MaxBytes) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(temp, bytes, token);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception) when (!token.IsCancellationRequested) { /* optional optimization */ }
        finally { try { File.Delete(temp); } catch (Exception) { /* best effort */ } }
    }
}
