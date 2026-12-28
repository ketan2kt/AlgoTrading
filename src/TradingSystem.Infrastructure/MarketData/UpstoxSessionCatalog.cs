using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace TradingSystem.Infrastructure.MarketData;

// Persist only the dated, filtered public instrument master. A new worker still
// has to match each identity to the database and receive fresh market data.
internal sealed class UpstoxSessionCatalog(string? homeDirectory, IDataProtectionProvider? protection)
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private readonly string? path = string.IsNullOrWhiteSpace(homeDirectory) || protection == null
        ? null : Path.Combine(homeDirectory, "data", "upstox-instruments.v1");

    private IDataProtector For(DateOnly day) => protection!.CreateProtector(
        "Sarthico.Upstox.Instruments.v1." + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture));

    private static bool Complete(Dictionary<string, JsonElement> rows) =>
        rows.ContainsKey("NSE_INDEX|Nifty 50") && rows.ContainsKey("BSE_INDEX|SENSEX") &&
        rows.Keys.Any(k => k.StartsWith("NSE_FO|", StringComparison.Ordinal)) &&
        rows.Keys.Any(k => k.StartsWith("BSE_FO|", StringComparison.Ordinal)) &&
        rows.All(p => p.Value.ValueKind == JsonValueKind.Object &&
            p.Value.TryGetProperty("instrument_key", out var key) && key.GetString() == p.Key);

    internal async Task<Dictionary<string, JsonElement>?> ReadAsync(DateOnly day, CancellationToken token)
    {
        if (path == null) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(750));
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, budget.Token);
            var rows = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(For(day).Unprotect(bytes));
            return rows != null && Complete(rows) ? rows : null;
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    internal async Task StoreAsync(DateOnly day, Dictionary<string, JsonElement> rows, CancellationToken token)
    {
        if (path == null) return;
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            if (!Complete(rows)) return;
            var bytes = For(day).Protect(JsonSerializer.SerializeToUtf8Bytes(rows));
            if (bytes.Length > MaxBytes) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(temp, bytes, token);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception)
        {
            // A storage error must not fail a successful live download.
            try { File.Delete(temp); } catch (Exception) { /* best effort */ }
        }
    }
}
