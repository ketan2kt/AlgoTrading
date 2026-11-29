using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class UpstoxPaperDataClient : ISwingScanDataSource
{
    private long swingRetryNotBeforeTicks;
    async Task<IReadOnlyList<SwingDay>> ISwingScanDataSource.IndexDaysAsync(string market, DateOnly through, CancellationToken token)
    {
        var key = UpstoxReplayBackupCapture.IndexKey(market) ?? throw new ArgumentException("Unsupported market.");
        return await SwingDaysAsync(key, through.AddDays(-120), through, token);
    }

    async Task<IReadOnlyList<SwingContract>> ISwingScanDataSource.ContractsAsync(string market, CancellationToken token)
    {
        await EnsureCatalogAsync(token);
        var result = new List<SwingContract>();
        foreach (var (key, row) in catalog)
        {
            if (Text(row, "underlying_symbol") != market || Text(row, "instrument_type") is not ("CE" or "PE")) continue;
            if (!row.TryGetProperty("expiry", out var expiry) || !expiry.TryGetInt64(out var epoch) ||
                epoch is < 1_000_000_000_000 or > 4_000_000_000_000) continue;
            var exchange = market == "SENSEX" ? "BSE" : "NSE";
            if (Text(row, "segment") != exchange + "_FO" || !key.StartsWith(exchange + "_FO|", StringComparison.Ordinal)) continue;
            var lot = Number(row, "lot_size");
            if (lot <= 0 || lot > int.MaxValue || lot != decimal.Truncate(lot)) continue;
            var c = new SwingContract(key, market, exchange, Text(row, "instrument_type")!, Number(row, "strike_price"),
                DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(epoch).ToOffset(TimeSpan.FromHours(5.5)).DateTime), (int)lot);
            SwingOpportunityScanner.ValidateContract(c);
            result.Add(c);
        }
        return result;
    }

    async Task<SwingDay?> ISwingScanDataSource.ContractDayAsync(string key, DateOnly date, CancellationToken token) =>
        (await SwingDaysAsync(key, date, date, token)).SingleOrDefault(x => x.Date == date);

    private async Task<IReadOnlyList<SwingDay>> SwingDaysAsync(string key, DateOnly from, DateOnly through, CancellationToken token)
    {
        // Scanner failures must not change paper quote backoff, capture subscriptions or execution state.
        if (clock.GetUtcNow().UtcTicks < Interlocked.Read(ref swingRetryNotBeforeTicks))
            throw new InvalidDataException("Swing history is waiting for provider recovery.");
        using var client = clients.CreateClient(UpstoxReplayBackupCapture.ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.upstox.com/v3/historical-candle/{Uri.EscapeDataString(key)}/days/1/{through:yyyy-MM-dd}/{from:yyyy-MM-dd}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration["ReplayBackup:UpstoxAnalyticsToken"]);
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            var wait = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - clock.GetUtcNow()) ?? TimeSpan.FromMinutes(1);
            Interlocked.Exchange(ref swingRetryNotBeforeTicks, clock.GetUtcNow().Add(wait > TimeSpan.Zero ? wait : TimeSpan.FromMinutes(1)).UtcTicks);
            response.EnsureSuccessStatusCode();
        }
        using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        return ParseSwingDays(result.RootElement);
    }

    internal static IReadOnlyList<SwingDay> ParseSwingDays(JsonElement root)
    {
        var days = Data(root).GetProperty("candles").EnumerateArray().Select(row =>
        {
            if (row.GetArrayLength() < 7) throw new InvalidDataException("Incomplete swing daily observation.");
            var at = DateTimeOffset.Parse(row[0].GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.None);
            return new SwingDay(DateOnly.FromDateTime(at.ToOffset(TimeSpan.FromHours(5.5)).DateTime),
                row[1].GetDecimal(), row[2].GetDecimal(), row[3].GetDecimal(), row[4].GetDecimal(), row[5].GetInt64(), row[6].GetDecimal());
        }).OrderBy(x => x.Date).ToArray();
        SwingOpportunityScanner.Validate(days);
        return days;
    }
}
