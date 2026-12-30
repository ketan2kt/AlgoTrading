using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

// Read-only API surface. No order, account, token-renewal or arming operations.
internal sealed partial class UpstoxPaperDataClient(IHttpClientFactory clients, IConfiguration configuration,
    IServiceScopeFactory scopes, UpstoxPaperQuoteCache quotes, TimeProvider clock,
    IWorkspaceIndexQuoteSink? displayQuotes = null, IBrokerBookReceiptSink? protection = null,
    PeerTurnVolumeCache? leaderCache = null, UpstoxSessionCatalog? sessionCatalog = null) : IDisposable
{
    private readonly CancellationTokenSource catalogLifetime = new();
    private Task? catalogLoad;
    private readonly object catalogSnapshotLock = new();
    private readonly SemaphoreSlim quoteGate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> requested = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GrowwQuoteRequest> identities = new(StringComparer.Ordinal);
    private Dictionary<string, JsonElement> catalog = new(StringComparer.Ordinal);
    private DateOnly catalogDate;
    private DateTimeOffset nextQuoteAt;
    private DateTimeOffset nextShadowAt;
    private long retryNotBeforeTicks;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, DateTimeOffset Requested, GrowwHistoricalCandles Data)> histories = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> historyReaders = new();
    private readonly ConcurrentDictionary<GrowwOptionChainRequest, (DateTimeOffset At, GrowwOptionChain Data)> chains = new();
    public bool Enabled => !string.IsNullOrWhiteSpace(configuration["ReplayBackup:UpstoxAnalyticsToken"]);
    public Task PrepareAsync(CancellationToken token) => EnsureCatalogAsync(token);
    // Display subscribers must use the same independently verified dated
    // exchange/expiry/strike/side identity as the paper data provider.
    internal string? CachedOptionKey(Instrument instrument)
        => instrument.Type is InstrumentType.CallOption or InstrumentType.PutOption ? CachedDerivativeKey(instrument) : null;

    internal string? CachedDerivativeKey(Instrument instrument)
    {
        lock (catalogSnapshotLock)
        {
            if (catalogDate != Today || instrument.Type == InstrumentType.Index) return null;
            var key = instrument.Exchange + "_FO|" + instrument.ExchangeToken;
            return catalog.TryGetValue(key, out var row) && Matches(row, instrument) ? key : null;
        }
    }
    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5)).DateTime);

    // Same catalog binding as the option socket. Only a closed minute is
    // eligible, never a cached miss or a request made before the boundary.
    public async Task<GrowwHistoricalCandle?> ReadOptionCloseAsync(
        SensexContinuationFeed.Binding binding, DateTimeOffset end, CancellationToken token)
    {
        if (clock.GetUtcNow() < end) return null;
        var rows = await ReadVerifiedStripAsync(binding, token);
        return rows.Where(row => GrowwHistoricalCandleImporter.ParseIndiaTimestamp(
            row.SourceTimestamp) == end.AddMinutes(-1)).Distinct().SingleOrDefault();
    }

    internal async Task<IReadOnlyList<GrowwHistoricalCandle>> ReadVerifiedStripAsync(
        SensexContinuationFeed.Binding binding, CancellationToken token)
    {
        var day = Today;
        if (!Verified(binding)) return [];
        using var response = await GetAsync("https://api.upstox.com/v3/historical-candle/intraday/" +
            Uri.EscapeDataString(binding.Key) + "/minutes/1", token);
        var history = UpstoxHistoricalCandleBackup.Parse(response.RootElement, day);
        return day == Today && Verified(binding) ? history.Candles : [];
    }

    // No catalog download, queueing behind foreground requests or restamping a cache hit.
    internal async Task<HistoricalQuoteObservation?> ReadShadowAsync(GrowwQuoteRequest request, CancellationToken token)
    {
        if (!Enabled || clock.GetUtcNow().UtcTicks < Interlocked.Read(ref retryNotBeforeTicks)) return null;
        var instrument = await FindAsync(request.Exchange, request.TradingSymbol, false, token);
        if (CachedOptionKey(instrument) is not { } key || !await quoteGate.WaitAsync(0, token)) return null;
        try
        {
            var now = clock.GetUtcNow();
            // Never move the foreground batch clock. At most one additional
            // single-instrument read per ten seconds and only in an idle gap.
            if (now < nextQuoteAt || now < nextShadowAt) return null;
            nextShadowAt = now.AddSeconds(10);
        }
        finally { quoteGate.Release(); }
        using var doc = await GetAsync("https://api.upstox.com/v3/market-quote/quotes?instrument_key=" +
            Uri.EscapeDataString(key), token);
        var received = clock.GetUtcNow();
        foreach (var row in Data(doc.RootElement).EnumerateObject())
            if (UpstoxReplayBackupCapture.TryRead(row.Value, received, out var id, out var quote, out var at) && id == key)
                return new(Guid.Empty, received, request, quote with { Source = "Upstox", ObservedAtUtc = at })
                    { Source = HistoricalQuoteObservation.UpstoxSnapshot, BrokerObservedAtUtc = at };
        return null;
    }

    public async Task<GrowwQuote> GetQuoteAsync(GrowwQuoteRequest request, CancellationToken token)
    {
        var instrument = await FindAsync(request.Exchange, request.TradingSymbol, false, token);
        var key = await KeyAsync(instrument, token);
        identities[key] = request;
        if (quotes.TryGet(key, clock.GetUtcNow(), out var cached)) return cached;
        requested[key] = clock.GetUtcNow();
        await quoteGate.WaitAsync(token);
        try
        {
            if (quotes.TryGet(key, clock.GetUtcNow(), out cached)) return cached;
            var delay = nextQuoteAt - clock.GetUtcNow();
            if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token);
            var now = clock.GetUtcNow();
            foreach (var old in requested.Where(x => now - x.Value > TimeSpan.FromMinutes(1)).Select(x => x.Key))
                requested.TryRemove(old, out _);
            requested[key] = now;
            var batch = requested.Keys.Order(StringComparer.Ordinal).Take(500).ToArray();
            if (!batch.Contains(key, StringComparer.Ordinal)) throw new InvalidDataException("Paper quote batch exceeds verified capacity.");
            nextQuoteAt = now.AddSeconds(3);
            using var result = await GetAsync("https://api.upstox.com/v3/market-quote/quotes?instrument_key=" +
                Uri.EscapeDataString(string.Join(',', batch)), token);
            var received = clock.GetUtcNow();
            var data = Data(result.RootElement);
            foreach (var row in data.EnumerateObject())
            {
                var identity = Text(row.Value, "instrument_token");
                if (identity is null || !batch.Contains(identity, StringComparer.Ordinal)) continue;
                if (identity.Contains("_INDEX|", StringComparison.Ordinal))
                {
                    if (UpstoxReplayBackupCapture.TryReadIndex(row.Value, received, out var quote, out var at))
                        Save(identity, quote, at);
                }
                else if (UpstoxReplayBackupCapture.TryRead(row.Value, received, out var id, out var quote, out var at))
                    Save(id, quote, at);
            }
            if (!quotes.TryGet(key, clock.GetUtcNow(), out cached))
                throw new InvalidDataException("Upstox paper quote lacks fresh price or a positive, uncrossed bid/ask book.");
            return cached;

            void Save(string identity, GrowwQuote quote, DateTimeOffset at)
            {
                quotes.Observe(identity, quote, at);
                if (!identities.TryGetValue(identity, out var mapped)) return;
                var liveQuote = quote with { Source = "Upstox", ObservedAtUtc = at };
                displayQuotes?.Observe(mapped, liveQuote, received);
                protection?.ObserveBrokerBook(mapped, liveQuote, received);
            }
        }
        finally { quoteGate.Release(); }
    }

    public async Task<GrowwHistoricalCandles> GetHistoryAsync(GrowwHistoricalCandleRequest request, CancellationToken token,
        bool refreshClose = false, bool scheduledClose = false)
    {
        if (request.CandleInterval != "1minute" || request.EndUtc <= request.StartUtc || request.EndUtc - request.StartUtc > TimeSpan.FromDays(15))
            throw new InvalidDataException("Paper fallback requires a bounded one-minute history request.");
        var instrument = await FindAsync(request.Exchange, request.GrowwSymbol, true, token);
        var key = await KeyAsync(instrument, token);
        var first = DateOnly.FromDateTime(request.StartUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var last = DateOnly.FromDateTime(request.EndUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var rows = new List<GrowwHistoricalCandle>();
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            var cacheKey = key + ":" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            // The continuity worker and minute readers can request the same pair together.
            // Only share the native history of this specific contract, never its caller's time bounds.
            var gate = historyReaders.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token);
            (DateTimeOffset At, DateTimeOffset Requested, GrowwHistoricalCandles Data) saved;
            try
            {
                var started = clock.GetUtcNow();
                if (!histories.TryGetValue(cacheKey, out saved) || refreshClose || day == Today &&
                    NeedsMinuteRefresh(saved.At, saved.Data, request.EndUtc, started, saved.Requested,
                        instrument.Type == InstrumentType.Index || EntryFuture(instrument),
                        requireVolume: EntryFuture(instrument),
                        niftyPair: instrument.Exchange == "NSE", scheduledClose: scheduledClose))
                {
                    var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var path = day == Today ? $"intraday/{Uri.EscapeDataString(key)}/minutes/1" :
                        $"{Uri.EscapeDataString(key)}/minutes/1/{date}/{date}";
                    using var result = await GetAsync("https://api.upstox.com/v3/historical-candle/" + path, token);
                    var parsed = UpstoxHistoricalCandleBackup.Parse(result.RootElement, day);
                    saved = (started, request.EndUtc, ClosedHistory(parsed, started));
                    // A delayed response after midnight must not replace usable minute
                    // history with an empty/partial day or prevent a normal warm-up.
                    if (!refreshClose || saved.Data.Candles.Any(c =>
                            GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp).AddMinutes(1) == request.EndUtc))
                        histories[cacheKey] = saved;
                }
            }
            finally { gate.Release(); }
            rows.AddRange(saved.Data.Candles.Where(x =>
            {
                var at = GrowwHistoricalCandleImporter.ParseIndiaTimestamp(x.SourceTimestamp);
                return at >= request.StartUtc && at.AddMinutes(1) <= request.EndUtc && at.AddMinutes(1) <= clock.GetUtcNow();
            }));
        }
        var ordered = rows.OrderBy(x => x.SourceTimestamp, StringComparer.Ordinal).ToArray();
        return new(ordered, ordered.LastOrDefault()?.Close ?? 0m, 1) { Source = "Upstox" };
    }

    public async Task<GrowwOptionChain> GetChainAsync(GrowwOptionChainRequest request, CancellationToken token)
    {
        if (chains.TryGetValue(request, out var saved) && clock.GetUtcNow() - saved.At < TimeSpan.FromSeconds(3)) return saved.Data;
        var key = UpstoxReplayBackupCapture.IndexKey(request.Underlying) ?? throw new InvalidDataException("Unsupported paper index.");
        if (!key.StartsWith(request.Exchange + "_", StringComparison.Ordinal)) throw new InvalidDataException("Index exchange mismatch.");
        await EnsureCatalogAsync(token);
        using var result = await GetAsync("https://api.upstox.com/v2/option/chain?instrument_key=" + Uri.EscapeDataString(key) +
            "&expiry_date=" + request.ExpiryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), token);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var instruments = await db.Instruments.AsNoTracking().Where(x => x.Exchange == request.Exchange &&
            x.ExpiryDate == request.ExpiryDate && x.IsActive &&
            (x.Type == InstrumentType.CallOption || x.Type == InstrumentType.PutOption)).ToListAsync(token);
        var verified = instruments.Where(x => catalog.TryGetValue(x.Exchange + "_FO|" + x.ExchangeToken, out var row) && Matches(row, x))
            .ToDictionary(x => x.Exchange + "_FO|" + x.ExchangeToken, StringComparer.Ordinal);
        var strikes = new List<GrowwOptionStrike>();
        decimal underlying = 0;
        foreach (var row in Data(result.RootElement).EnumerateArray())
        {
            if (Text(row, "underlying_key") != key || Text(row, "expiry") != request.ExpiryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                throw new InvalidDataException("Option chain identity mismatch.");
            underlying = Number(row, "underlying_spot_price");
            var strike = Number(row, "strike_price");
            var call = Contract(row, "call_options", InstrumentType.CallOption, strike);
            var put = Contract(row, "put_options", InstrumentType.PutOption, strike);
            if (call is not null || put is not null) strikes.Add(new(strike, call, put));
        }
        if (underlying <= 0 || strikes.Count == 0) throw new InvalidDataException("No verified option chain contracts.");
        var chain = new GrowwOptionChain(underlying, strikes) { Source = "Upstox" };
        chains[request] = (clock.GetUtcNow(), chain);
        return chain;

        GrowwOptionContract? Contract(JsonElement row, string name, InstrumentType type, decimal strike)
        {
            if (!row.TryGetProperty(name, out var leg) || Text(leg, "instrument_key") is not { } id ||
                !verified.TryGetValue(id, out var instrument) || instrument.Type != type || instrument.StrikePrice != strike) return null;
            var market = leg.GetProperty("market_data");
            GrowwOptionGreeks? greeks = leg.TryGetProperty("option_greeks", out var g) ? new(Number(g, "delta"), Number(g, "gamma"),
                Number(g, "theta"), Number(g, "vega"), Number(g, "rho"), Number(g, "iv")) : null;
            return new(instrument.TradingSymbol, Number(market, "ltp"), Number(market, "oi"), Number(market, "volume"), greeks);
        }
    }

    private async Task<Instrument> FindAsync(string exchange, string symbol, bool historical, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        return await db.Instruments.AsNoTracking().SingleOrDefaultAsync(x => x.Exchange == exchange && x.IsActive &&
            (historical ? x.GrowwSymbol == symbol : x.TradingSymbol == symbol), token) ??
            throw new InvalidDataException("Paper instrument is not synchronized.");
    }

    private async Task<string> KeyAsync(Instrument instrument, CancellationToken token)
    {
        await EnsureCatalogAsync(token);
        var key = instrument.Type == InstrumentType.Index ? UpstoxReplayBackupCapture.IndexKey(instrument.TradingSymbol) :
            instrument.Exchange + "_FO|" + instrument.ExchangeToken;
        if (key is null || !catalog.TryGetValue(key, out var row) || !Matches(row, instrument))
            throw new InvalidDataException("Exact Upstox paper contract mapping is unavailable.");
        return key;
    }

    // Reuse the exact dated contract identity for execution; no market subscription or quote mutation.
    internal async Task<(string Key, int FreezeQuantity)> ExecutionContractAsync(Instrument instrument, CancellationToken token)
    {
        if (instrument.Type is not (InstrumentType.CallOption or InstrumentType.PutOption))
            throw new InvalidDataException("Only mapped index options are eligible for this execution adapter.");
        var key = await KeyAsync(instrument, token);
        var freeze = Number(catalog[key], "freeze_quantity");
        if (freeze <= 0 || freeze > int.MaxValue || freeze != decimal.Truncate(freeze))
            throw new InvalidDataException("Upstox contract freeze quantity is unavailable.");
        return (key, (int)freeze);
    }

    internal static bool Matches(JsonElement row, Instrument instrument)
    {
        if (instrument.Type == InstrumentType.Index) return UpstoxHistoricalCandleBackup.Matches(row, instrument, instrument.TradingSymbol);
        var market = Text(row, "underlying_symbol");
        if (market is not ("NIFTY" or "SENSEX") || !instrument.TradingSymbol.StartsWith(market, StringComparison.Ordinal) ||
            Text(row, "instrument_key") != instrument.Exchange + "_FO|" + instrument.ExchangeToken ||
            Text(row, "segment") != instrument.Exchange + "_FO" || Number(row, "lot_size") != instrument.LotSize ||
            instrument.TickSize <= 0m || Number(row, "tick_size") / 100m != InstrumentPriceIncrement.FromGrowwInstrumentMaster(instrument.TickSize) || instrument.ExpiryDate is not { } expiry ||
            !row.TryGetProperty("expiry", out var exp) || !exp.TryGetInt64(out var epoch) || epoch is < 1_000_000_000_000 or > 4_000_000_000_000 ||
            DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(epoch).ToOffset(TimeSpan.FromHours(5.5)).DateTime) != expiry) return false;
        return instrument.Type switch
        {
            InstrumentType.Future => Text(row, "instrument_type") == "FUT",
            InstrumentType.CallOption => Text(row, "instrument_type") == "CE" && Number(row, "strike_price") == instrument.StrikePrice,
            InstrumentType.PutOption => Text(row, "instrument_type") == "PE" && Number(row, "strike_price") == instrument.StrikePrice,
            _ => false
        };
    }

    // A quote deadline cancels ONLY that waiter, not the shared daily download.
    // Retain the exchange date on which the download began, including at rollover.
    private Task EnsureCatalogAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (catalogSnapshotLock)
        {
            var date = Today;
            if (catalogDate == date && catalog.Count > 0) return Task.CompletedTask;
            if (catalogLoad is null || catalogLoad.IsCompleted)
            {
                var lifetime = catalogLifetime.Token;
                catalogLoad = Task.Run(() => LoadCatalogAsync(date, lifetime), lifetime);
                _ = catalogLoad.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            return catalogLoad.WaitAsync(token);
        }
    }

    private async Task LoadCatalogAsync(DateOnly date, CancellationToken lifetime)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        var mapped = sessionCatalog == null ? null : await sessionCatalog.ReadAsync(date, token);
        if (mapped != null && date == Today)
        {
            PublishCatalog(date, mapped);
            return;
        }
        using var client = clients.CreateClient(UpstoxReplayBackupCapture.CatalogClientName);
        // Buffer compressed bytes before parsing: bounded HTTP lifetime, no slow response stream held during JSON parsing.
        var bytes = await client.GetByteArrayAsync("https://assets.upstox.com/market-quote/instruments/exchange/complete.json.gz", token);
        using var compressed = new MemoryStream(bytes);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        mapped = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        await foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(gzip, cancellationToken: token))
        {
            if (Text(row, "instrument_type") == "INDEX"
                ? Text(row, "instrument_key") is not ("NSE_INDEX|Nifty 50" or "BSE_INDEX|SENSEX")
                : Text(row, "underlying_symbol") is not ("NIFTY" or "SENSEX")) continue;
            if (Text(row, "instrument_key") is { } key && !mapped.TryAdd(key, row))
                throw new InvalidDataException("Duplicate Upstox catalog identity.");
        }
        token.ThrowIfCancellationRequested();
        if (date != Today || mapped.Count == 0) throw new InvalidDataException("No current Upstox catalog.");
        PublishCatalog(date, mapped);
        if (sessionCatalog != null) _ = sessionCatalog.StoreAsync(date, mapped, lifetime);
    }

    private void PublishCatalog(DateOnly date, Dictionary<string, JsonElement> mapped)
    {
        lock (catalogSnapshotLock) { catalog = mapped; catalogDate = date; }
        histories.Clear(); chains.Clear();
        foreach (var key in requested.Where(x => clock.GetUtcNow() - x.Value > TimeSpan.FromMinutes(1)).Select(x => x.Key))
        { requested.TryRemove(key, out _); identities.TryRemove(key, out _); }
    }

    private async Task<JsonDocument> GetAsync(string uri, CancellationToken token)
    {
        if (clock.GetUtcNow().UtcTicks < Interlocked.Read(ref retryNotBeforeTicks))
            throw new GrowwApiException("Upstox read-only requests are waiting for broker recovery.", "BACKUP_BACKOFF");
        using var client = clients.CreateClient(UpstoxReplayBackupCapture.ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration["ReplayBackup:UpstoxAnalyticsToken"]);
        using var response = await client.SendAsync(request, token);
        if ((int)response.StatusCode == 429)
        {
            nextQuoteAt = clock.GetUtcNow() + (response.Headers.RetryAfter?.Delta ??
                (response.Headers.RetryAfter?.Date - clock.GetUtcNow()) ?? TimeSpan.FromMinutes(1));
            Interlocked.Exchange(ref retryNotBeforeTicks, nextQuoteAt.UtcTicks);
            throw new GrowwApiException("Upstox read-only quota is backing off.", "BACKUP_RATE_LIMIT", 429);
        }
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            Interlocked.Exchange(ref retryNotBeforeTicks, clock.GetUtcNow().AddMinutes(1).UtcTicks);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }
    private static JsonElement Data(JsonElement root) => Text(root, "status") == "success" && root.TryGetProperty("data", out var data)
        ? data : throw new InvalidDataException("Upstox data response is invalid.");
    private static string? Text(JsonElement row, string name) => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static decimal Number(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : 0;
    // A request started before the boundary may contain a still-forming candle.
    // Never promote it to completed just because the response arrived later.
    internal static GrowwHistoricalCandles ClosedHistory(GrowwHistoricalCandles history, DateTimeOffset started)
    {
        var closed = history.Candles.Where(c =>
            GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp).AddMinutes(1) <= started)
            .OrderBy(c => c.SourceTimestamp, StringComparer.Ordinal).ToArray();
        return history with { Candles = closed, ClosingPrice = closed.LastOrDefault()?.Close };
    }

    // A cached BSE placeholder is just as incomplete as a missing NSE minute.
    internal static bool EntryFuture(Instrument instrument) =>
        instrument.Type == InstrumentType.Future && (instrument.Exchange == "NSE" ||
            instrument.Exchange == "BSE" && instrument.TradingSymbol.StartsWith("SENSEX", StringComparison.Ordinal));

    internal static bool NeedsMinuteRefresh(DateTimeOffset fetched, GrowwHistoricalCandles history,
        DateTimeOffset requestedEnd, DateTimeOffset now, DateTimeOffset? previousRequest = null,
        bool entryMinute = false, bool requireVolume = false, bool niftyPair = false, bool scheduledClose = false)
    {
        var close = NiftyClosedMinuteRefresh.CloseAt(requestedEnd);
        if (now - fetched >= TimeSpan.FromSeconds(15) || fetched < close) return true;
        // The minute worker timestamps its attempt before the instrument lookup.
        // A lookup/queue delay must not consume its only early retry. Bound this
        // exception to the repair window and the ordinary late retry.
        var retryDue = previousRequest is { } prior && prior >= close && prior <= fetched &&
            requestedEnd <= now && requestedEnd - prior >= TimeSpan.FromSeconds(4);
        var early = entryMinute && requestedEnd >= close.AddMilliseconds(400) && requestedEnd <= now &&
            (NiftyClosedMinuteRefresh.EarlyRepair(fetched, now) ||
             // At 11:58 the worker began at +196 but the DB lookup took it past
             // +400. Its one scheduled repair must not return that same miss.
             scheduledClose && !niftyPair && previousRequest is { } began && began <= fetched &&
             fetched < requestedEnd && NiftyClosedMinuteRefresh.EarlyRepair(began, requestedEnd));
        // A 400ms repair replaces the first request in the cache, but the worker
        // still retries at first + 4s. Don't spend that retry on the cached miss.
        var ms = (requestedEnd - close).TotalMilliseconds;
        var repairWindow = entryMinute && requestedEnd <= now &&
            (ms is >= 4000 and < 8000 && fetched < close.AddSeconds(4) ||
             niftyPair && NiftyClosedMinuteRefresh.PairRepairWindow(ms) &&
                fetched < close.AddMilliseconds(ms < 1500 ? 800 : 8500));
        // A late repair must not push a missed close past the regular Nifty
        // +17/+32/+47s continuity reads. Use the scheduled slot, not the
        // time spent looking up instruments on the previous probe.
        var continuity = entryMinute && niftyPair && requestedEnd <= now && ms >= 17000 &&
            fetched < close.AddSeconds(2 + 15 * (int)((ms - 2000) / 15000)) &&
            now - fetched >= TimeSpan.FromSeconds(4);
        // On a mid-minute boot or route change, the bounded minute worker
        // can spend BOTH attempts after +12s. Do not give it the same stale
        // payload twice. Share a concurrent refresh; never force an old day,
        // a complete response or a general history consumer past the TTL.
        var lateWorker = scheduledClose && entryMinute && requestedEnd <= now &&
            ms >= 12000 && now < close.AddMinutes(1) && fetched <= requestedEnd.AddSeconds(-1);
        return (lateWorker || continuity || now < close.AddSeconds(12) &&
            (early || retryDue || repairWindow || now - fetched >= TimeSpan.FromSeconds(4))) &&
            !history.Candles.Any(c =>
                (!requireVolume || c.Volume > 0) &&
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp) == close.AddMinutes(-1));
    }

    public void Dispose()
    {
        catalogLifetime.Cancel();
        catalogLifetime.Dispose();
        quoteGate.Dispose();
        foreach (var gate in historyReaders.Values) gate.Dispose();
    }
}
