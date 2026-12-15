using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure;
using TradingSystem.Infrastructure.Broker.Groww;

// Permanent operator-only research export: no web host/worker is started,
// the database is READ ONLY, token renewal is impossible and no order client
// is resolved. Only expiry/contract/candle GETs use the existing valid token.
var phase = "PlanValidation";
try
{
    var closeOnly = args.Length == 3 && args[1] == "--index-close";
    if (args.Length != 3 || !Directory.Exists(args[0]) || (!closeOnly && File.Exists(args[2])))
        throw new ArgumentException("Use <existing-website-content-root> <bounded-plan.json> <new-output.json>.");
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
    var closeDate = closeOnly ? DateOnly.ParseExact(args[2], "yyyy-MM-dd", CultureInfo.InvariantCulture) : default;
    Plan[] requests = closeOnly ? [] : JsonSerializer.Deserialize<Plan[]>(await File.ReadAllTextAsync(args[1]), json)
        ?? throw new InvalidDataException("A bounded research plan is required.");
    var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
    if (closeOnly ? closeDate < today.AddDays(-10) || closeDate >= today :
        requests.Length is < 1 or > 9 || requests.Any(p => p.Market is not ("nifty" or "sensex") ||
            p.Date.Year < 2020 || p.Date >= today || p.ReferencePrice <= 0m))
        throw new InvalidDataException("Only1–9 completed dated index plans with explicit positive reference prices are permitted.");
    var configuration = new ConfigurationBuilder().SetBasePath(Path.GetFullPath(args[0]))
        .AddJsonFile("appsettings.json").AddJsonFile("appsettings.Production.json", optional: true)
        .AddEnvironmentVariables(prefix: "APPSETTING_").AddEnvironmentVariables().Build();
    var connection = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("TradingDatabase"))
    {
        Timeout = 10, CommandTimeout = 10, ApplicationName = "ReadOnlyHistoricalMarketDataExport"
    };
    connection.Options = (connection.Options + " -c default_transaction_read_only=on -c statement_timeout=10000").Trim();
    var safeConfig = new ConfigurationBuilder().AddConfiguration(configuration).AddInMemoryCollection(
        new Dictionary<string, string?> { ["ConnectionStrings:TradingDatabase"] = connection.ConnectionString }).Build();
    var services = new ServiceCollection();
    services.AddLogging(builder => builder.ClearProviders());
    services.AddTradingSystemInfrastructure(safeConfig);
    var keyPath = configuration["DataProtection:KeysPath"];
    var keys = string.IsNullOrWhiteSpace(keyPath) ? Path.Combine(Path.GetFullPath(args[0]), ".data-protection-keys") : Path.GetFullPath(keyPath);
    if (!Directory.Exists(keys)) throw new InvalidOperationException("Existing website key ring unavailable; no key will be generated.");
    services.AddDataProtection().SetApplicationName("TradingSystem")
        .PersistKeysToFileSystem(new DirectoryInfo(keys)).DisableAutomaticKeyGeneration();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    phase = "ReadExistingToken";
    var token = await scope.ServiceProvider.GetRequiredService<IGrowwTokenVault>().GetValidTokenAsync(limit.Token)
        ?? throw new InvalidOperationException("No currently valid stored token; this exporter never renews authentication.");
    using var gateway = new GrowwReadOnlyGateway(provider.GetRequiredService<IHttpClientFactory>(),
        new ExistingTokenOnly(token), provider.GetRequiredService<IOptions<GrowwOptions>>(), TimeProvider.System);
    if (closeOnly)
    {
        // Read-only operator verification: two adjacent native minutes, never a quote or an order.
        var close = new DateTimeOffset(closeDate.ToDateTime(new TimeOnly(15, 30)), TimeSpan.FromMinutes(330));
        foreach (var (market, exchange) in new[] { ("NIFTY", "NSE"), ("SENSEX", "BSE") })
        {
            phase = market + ":IndexClose";
            var history = await gateway.GetHistoricalCandlesAsync(new(exchange, "CASH", exchange + "-" + market,
                close.AddMinutes(-2).ToUniversalTime(), close.ToUniversalTime(), "1minute"), limit.Token);
            if (history.Source != "Groww" || history.IntervalInMinutes != 1)
                throw new InvalidDataException("Unexpected index data source.");
            foreach (var row in history.Candles.Where(c => c.SourceTimestamp ==
                         close.AddMinutes(-2).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) ||
                         c.SourceTimestamp == close.AddMinutes(-1).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)))
                Console.WriteLine(JsonSerializer.Serialize(new { market, history.Source, row }));
        }
        return;
    }
    var results = new List<object>();
    foreach (var plan in requests)
    {
        var exchange = plan.Market == "sensex" ? "BSE" : "NSE";
        var underlying = plan.Market switch { "nifty" => "NIFTY", _ => "SENSEX" };
        var expiries = new List<DateOnly>();
        var month = new DateOnly(plan.Date.Year, plan.Date.Month, 1);
        for (var offset = 0; offset < 3 && !expiries.Any(e => e > plan.Date); offset++)
        {
            var at = month.AddMonths(offset);
            phase = underlying + ":HistoricalExpiries";
            expiries.AddRange(await gateway.GetHistoricalExpiriesAsync(exchange, underlying, at.Year, at.Month, limit.Token));
            await Task.Delay(500, limit.Token);
        }
        var expiry = expiries.Where(e => e > plan.Date).Order().Select(e => (DateOnly?)e).FirstOrDefault()
            ?? throw new InvalidDataException("No independently listed non-expiry-day contract is available.");
        phase = underlying + ":HistoricalContracts";
        var listed = await gateway.GetHistoricalContractsAsync(exchange, underlying, expiry, limit.Token);
        foreach (var right in new[] { "CE", "PE" })
        {
            var contract = listed.Select(symbol => new { symbol, parts = symbol.Split('-') })
                .Where(c => c.parts.Length == 5 && c.parts[0] == exchange && c.parts[1] == underlying && c.parts[4] == right &&
                    decimal.TryParse(c.parts[3], NumberStyles.Number, CultureInfo.InvariantCulture, out _))
                .OrderBy(c => Math.Abs(decimal.Parse(c.parts[3], CultureInfo.InvariantCulture) - plan.ReferencePrice))
                .ThenBy(c => decimal.Parse(c.parts[3], CultureInfo.InvariantCulture)).FirstOrDefault()?.symbol
                ?? throw new InvalidDataException("No independently listed option matches the selected side.");
            var start = new DateTimeOffset(plan.Date.ToDateTime(new TimeOnly(9, 15)), TimeSpan.FromHours(5.5));
            phase = underlying + ":HistoricalCandles:" + right;
            object history; int count;
            try
            {
                var parsed = await gateway.GetHistoricalCandlesAsync(new(exchange, "FNO", contract, start, start.AddMinutes(375), "1minute"), limit.Token);
                history = parsed; count = parsed.Candles.Count;
            }
            catch (GrowwApiException error) when (error.ErrorCode == "MALFORMED_RESPONSE")
            {
                // Research retains the successful market-data payload for
                // schema diagnosis; it never promotes it to verified fills.
                var raw = await SafeRawHistory.ReadAsync(provider.GetRequiredService<IHttpClientFactory>(), token,
                    exchange, contract, start, limit.Token);
                count = raw["candles"].GetArrayLength(); history = new { rawPayload = raw, typedParserRejected = true };
                Console.WriteLine("Typed history rejected; safe payload fields: " + string.Join(",", raw.Select(p => p.Key + ":" + p.Value.ValueKind)));
            }
            results.Add(new { plan.Market, plan.Date, plan.ReferencePrice, expiry, contract, history });
            // A later provider timeout must not discard already retrieved
            // historical contracts. This is explicitly partial research data.
            await using (var checkpoint = new FileStream(args[2] + ".partial", FileMode.Create, FileAccess.Write))
                await JsonSerializer.SerializeAsync(checkpoint, new { complete = false, results }, json, limit.Token);
            Console.WriteLine(FormattableString.Invariant($"{plan.Market} {plan.Date:yyyy-MM-dd} {right}: {count} historical candles."));
            await Task.Delay(500, limit.Token);
        }
    }
    await using var file = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write);
    await JsonSerializer.SerializeAsync(file, new
    {
        source = "Existing Groww historical GETs; existing token in memory only; database read-only; no authentication renewal, orders or host services.",
        scope = "Historical option OHLC/volume/OI research data, NOT bid/ask depth, executed fills, certified lot metadata or actual ledger parity.", results
    }, json, limit.Token);
}
catch (Exception exception)
{
    // Configuration/token/request contents must never enter diagnostic output.
    Console.Error.WriteLine("Historical market-data export failed: " + exception.GetType().Name + "; phase=" + phase);
    if (exception is GrowwApiException broker)
    {
        Console.Error.WriteLine("HTTP status=" + broker.StatusCode);
        if (broker.ErrorCode is { Length: <= 64 } code && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            Console.Error.WriteLine("Broker error code=" + code);
        if (broker.ErrorCode == "MALFORMED_RESPONSE" && phase.Contains(":HistoricalCandles:", StringComparison.Ordinal))
            Console.Error.WriteLine("Candle schema diagnostic=" + broker.Message);
    }
    Environment.ExitCode = 1;
}

internal sealed record Plan(string Market, DateOnly Date, decimal ReferencePrice);
internal sealed class ExistingTokenOnly(string token) : IGrowwAccessTokenProvider
{
    public ValueTask<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(token); }
}

internal static class SafeRawHistory
{
    private static readonly string[] Fields = ["candles", "closing_price", "start_time", "end_time", "interval_in_minutes"];
    internal static async Task<Dictionary<string, JsonElement>> ReadAsync(IHttpClientFactory factory, string token,
        string exchange, string contract, DateTimeOffset start, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/historical/candles?exchange=" + exchange +
            "&segment=FNO&groww_symbol=" + Uri.EscapeDataString(contract) + "&start_time=" +
            start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "&end_time=" +
            start.AddMinutes(375).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "&candle_interval=1minute");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-API-VERSION", "1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var client = factory.CreateClient("GrowwReadOnlyApi");
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (document.RootElement.GetProperty("status").GetString() != "SUCCESS")
            throw new InvalidDataException("Raw history was not a successful market-data payload.");
        var payload = document.RootElement.GetProperty("payload");
        var candles = payload.GetProperty("candles");
        foreach (var row in candles.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is < 6 or > 7)
                throw new InvalidDataException("Historical row has an unrecognized market-data shape.");
            for (var i = 0; i < row.GetArrayLength(); i++)
                if (row[i].ValueKind is not (JsonValueKind.Number or JsonValueKind.Null) &&
                    !(row[i].ValueKind == JsonValueKind.String && (i == 0 ?
                        DateTimeOffset.TryParse(row[i].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _) :
                        decimal.TryParse(row[i].GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out _))))
                    throw new InvalidDataException("A raw history field is not allowlisted public market data.");
        }
        return Fields.Where(name => payload.TryGetProperty(name, out _)).ToDictionary(name => name, name => payload.GetProperty(name).Clone());
    }
}
