using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using TradingSystem.Api.Controllers;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Broker;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed class PaperDataFallbackIntegrationTests
{
    [DockerFact]
    public async Task ClosingMinuteSurvivesDelayedBackupMidnightAndRepeatedRepair()
    {
        var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
        if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal))
            throw new InvalidOperationException("Only an explicit loopback test database is permitted.");
        await using var container = local is null ? new PostgreSqlBuilder("postgres:18.4-alpine").Build() : null;
        if (container is not null) await container.StartAsync(CancellationToken.None);
        var connection = local ?? container!.GetConnectionString();
        var clock = new Clock { Now = new DateTimeOffset(2026, 12, 15, 9, 59, 0, TimeSpan.Zero) };
        var final = clock.Now;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddSingleton<IGrowwTokenVault>(new ActiveVault());
        services.AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var indexes = new List<Instrument>();
        var catalog = new List<object>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await db.Database.EnsureCreatedAsync();
        foreach (var (market, exchange) in new[] { ("NIFTY", "NSE"), ("SENSEX", "BSE") })
        {
            var index = new Instrument(Guid.NewGuid(), exchange, market, InstrumentSegment.Cash, InstrumentType.Index, final);
            index.UpdateIndexBrokerMetadata((indexes.Count + 1).ToString(CultureInfo.InvariantCulture), exchange + "-" + market);
            indexes.Add(index);
            db.Instruments.Add(index);
            catalog.Add(new { instrument_type = "INDEX", segment = exchange + "_INDEX", instrument_key = UpstoxReplayBackupCapture.IndexKey(market) });
            foreach (var source in new[] { "Groww", "Upstox" })
                db.Candles.Add(new Candle(Guid.NewGuid(), index.Id, final.AddMinutes(market == "SENSEX" ? -2 : -1),
                    60, 100, 102, 98, 101, 0, source));
        }
        await db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ReplayBackup:UpstoxAnalyticsToken"] = "test-read-only-token" }).Build();
        using var handler = new DataHandler(clock, catalog, indexes) { HistoricalMinute = final.AddMinutes(-1) };
        using var backup = new UpstoxPaperDataClient(new Factory(handler), config, scopes, new UpstoxPaperQuoteCache(), clock);
        var primary = new FailedPrimary(clock, indexes) { Available = true, HistoricalMinute = final };
        var queue = new MarketWorkspaceRefreshQueue();
        IndexSessionCloseRecovery Worker() => new(scopes, primary, backup, queue,
            Microsoft.Extensions.Options.Options.Create(new LiveNiftyOptions { Enabled = true }), clock,
            NullLogger<IndexSessionCloseRecovery>.Instance);
        var worker = Worker();
        await worker.RecoverAsync(CancellationToken.None);
        Assert.Empty(handler.Methods);
        Assert.Equal(0, primary.HistoryCalls);
        Assert.Equal(final.AddSeconds(75), IndexSessionCloseRecovery.NextCheck(clock.Now));
        clock.Now = final.AddSeconds(75);
        await worker.RecoverAsync(CancellationToken.None);
        Assert.Equal(2, await db.Candles.CountAsync(c => c.OpenTimeUtc == final && c.Source == "Groww"));
        Assert.False(await db.Candles.AnyAsync(c => c.OpenTimeUtc == final && c.Source == "Upstox"));
        clock.Now = final.AddHours(10);
        await Worker().RecoverAsync(CancellationToken.None); // Dated history still incomplete, cached after midnight.
        handler.HistoricalMinute = final;
        await worker.RecoverAsync(CancellationToken.None);
        var calls = handler.Methods.Count;
        await Worker().RecoverAsync(CancellationToken.None);
        Assert.Equal(calls, handler.Methods.Count);
        Assert.Equal(2, primary.HistoryCalls);
        foreach (var index in indexes)
        {
            Assert.Equal(2, await db.Candles.CountAsync(c => c.InstrumentId == index.Id && c.OpenTimeUtc == final));
            Assert.Equal(2, await db.Candles.CountAsync(c => c.InstrumentId == index.Id && c.Close == 101));
        }
        Assert.True(queue.Read("nifty").TryRead(out _));
        Assert.True(queue.Read("sensex").TryRead(out _));

        // A one-day operator backfill must see those same IST rows, not duplicate
        // them 5h30 later or mistake an Upstox minute for a Groww one.
        var controller = new ResearchBackfillController(primary, db, clock);
        var day = DateOnly.FromDateTime(final.UtcDateTime);
        foreach (var market in new[] { "nifty", "sensex" })
        {
            var result = await controller.Backfill(new(market, day, day), CancellationToken.None);
            var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result.Result);
            Assert.Equal(0, Assert.IsType<ResearchBackfillResponse>(ok.Value).Added);
        }
        Assert.Equal(8, await db.Candles.CountAsync());
    }

    private sealed class ActiveVault : IGrowwTokenVault
    {
        public Task<string?> GetValidTokenAsync(CancellationToken token) => Task.FromResult<string?>("test");
        public Task<GrowwTokenStatus> GetStatusAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<GrowwTokenStatus> StoreAsync(string accessToken, string actor, CancellationToken token) =>
            throw new NotSupportedException();
    }

    [DockerFact]
    public async Task PrimaryOutageBothUseVerifiedBackupDataAndRecoverSessionStateAfterRestart()
    {
        var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
        // Optional loopback-only scratch database for Windows hosts without Docker.
        if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal))
            throw new InvalidOperationException("Only an explicit loopback test database is permitted.");
        await using var container = local is null ? new PostgreSqlBuilder("postgres:18.4-alpine").Build() : null;
        if (container is not null) await container.StartAsync(CancellationToken.None);
        var connection = local ?? container!.GetConnectionString();
        var clock = new Clock();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        var pause = new RouteSavePause();
        services.AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection).AddInterceptors(pause));
        services.AddSingleton(new MarketDataValidator(clock, TimeSpan.FromSeconds(30)));
        services.AddSingleton(new CandleAggregator(60));
        services.AddSingleton<MarketDataHealthMonitor>();
        services.AddScoped<IMarketDataPersistence, EfMarketDataPersistence>();
        services.AddScoped<MarketDataProcessor>();
        services.AddScoped<GrowwHistoricalCandleImporter>();
        services.AddSingleton<PaperBrokerStateStore>();
        services.AddSingleton<IPaperBrokerJournal, EfPaperBrokerJournal>();
        services.AddSingleton<PaperBrokerGateway>();
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var instruments = new List<Instrument>();
        var catalog = new List<object>();
        foreach (var (market, exchange, lot) in new[] { ("NIFTY", "NSE", 65), ("SENSEX", "BSE", 20) })
        {
            var index = new Instrument(Guid.NewGuid(), exchange, market, InstrumentSegment.Cash, InstrumentType.Index, clock.Now);
            index.UpdateIndexBrokerMetadata((instruments.Count + 1).ToString(CultureInfo.InvariantCulture), exchange + "-" + market);
            instruments.Add(index);
            catalog.Add(new { instrument_type = "INDEX", segment = exchange + "_INDEX", instrument_key = UpstoxReplayBackupCapture.IndexKey(market) });
            foreach (var type in new[] { InstrumentType.Future, InstrumentType.CallOption, InstrumentType.PutOption })
            {
                var side = type == InstrumentType.Future ? "FUT" : type == InstrumentType.CallOption ? "CE" : "PE";
                var instrument = new Instrument(Guid.NewGuid(), exchange, market + "26NOV100" + side, InstrumentSegment.FuturesAndOptions, type, clock.Now);
                var number = (instruments.Count + 100).ToString(CultureInfo.InvariantCulture);
                instrument.UpdateBrokerMetadata(number, market + "-" + side, new(2026, 11, 24), type == InstrumentType.Future ? null : 100, lot, .05m);
                instruments.Add(instrument);
                catalog.Add(new { instrument_type = side, segment = exchange + "_FO", instrument_key = exchange + "_FO|" + number,
                    underlying_symbol = market, lot_size = lot, tick_size = 5, strike_price = 100,
                    expiry = new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.FromHours(5.5)).ToUnixTimeMilliseconds() });
            }
        }
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Instruments.AddRange(instruments); await db.SaveChangesAsync();
            foreach (var (exchange, market) in new[] { ("BSE", "SENSEX"), ("NSE", "NIFTY") })
            {
                var expiry = new DateOnly(2026, 11, 24);
                var pair = await PaperDataContinuityService.ProbeContractsAsync(db, exchange, market, expiry, 100, default);
                Assert.Equal(2, pair.Count);
                Assert.Contains(pair, x => x.Type == InstrumentType.CallOption);
                Assert.Contains(pair, x => x.Type == InstrumentType.PutOption);
                Assert.Empty(await PaperDataContinuityService.ProbeContractsAsync(db, exchange, market, expiry, 0, default));
                Assert.Empty(await PaperDataContinuityService.ProbeContractsAsync(db, exchange, market, expiry.AddDays(1), 100, default));
            }
        }
        using var handler = new DataHandler(clock, catalog, instruments);
        var factory = new Factory(handler);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ReplayBackup:UpstoxAnalyticsToken"] = "test-read-only-token" }).Build();
        var cache = new UpstoxPaperQuoteCache();
        using var client = new UpstoxPaperDataClient(factory, config, scopes, cache, clock);
        using var state = new PaperDataSource(scopes, clock);
        var paperBroker = provider.GetRequiredService<PaperBrokerGateway>();
        var niftyCall = instruments.Single(x => x.Type == InstrumentType.CallOption && x.TradingSymbol.StartsWith("NIFTY", StringComparison.Ordinal));
        var orderRequest = new BrokerOrderRequest("continuity-entry", niftyCall.Id, Direction.Buy, 65, 100, 20);
        await paperBroker.SubmitAsync(orderRequest, CancellationToken.None);
        var partialEntry = await paperBroker.ProcessNextFillAsync(orderRequest.ClientReference, CancellationToken.None);
        Assert.Equal(OrderState.PartiallyFilled, partialEntry.State);
        Assert.Equal(20, partialEntry.FilledQuantity);
        var primary = new FailedPrimary(clock, instruments);
        var gateway = new PaperMarketDataGateway(primary, client, state, clock);
        await client.PrepareAsync(CancellationToken.None);
        foreach (var instrument in instruments)
        {
            var key = instrument.Type == InstrumentType.Index ? UpstoxReplayBackupCapture.IndexKey(instrument.TradingSymbol)! :
                instrument.Exchange + "_FO|" + instrument.ExchangeToken;
            // Existing recorder's warm snapshots are reused without another request.
            cache.Observe(key, instrument.Type == InstrumentType.Index
                ? new(100, null, null, null, null, null, null, null, null)
                : new(100, clock.Now.ToUnixTimeMilliseconds(), 99, 500, 101, 600, 1000, 100, null), clock.Now);
            var quote = await gateway.GetQuoteAsync(new(instrument.Exchange, instrument.Type == InstrumentType.Index ? "CASH" : "FNO",
                instrument.TradingSymbol), CancellationToken.None);
            Assert.Equal("Upstox", quote.Source);
            if (instrument.Type != InstrumentType.Index) { Assert.Equal(500, quote.BidQuantity); Assert.Equal(600, quote.OfferQuantity); }
            var history = await gateway.GetHistoricalCandlesAsync(new(instrument.Exchange,
                instrument.Type == InstrumentType.Index ? "CASH" : "FNO", instrument.GrowwSymbol!,
                clock.Now.AddMinutes(-2), clock.Now, "1minute"), CancellationToken.None);
            Assert.Equal("Upstox", history.Source); Assert.Single(history.Candles);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var importer = new GrowwHistoricalCandleImporter(db);
            Assert.Equal(1, await importer.ImportAsync(instrument, history, clock.Now, CancellationToken.None));
            Assert.Equal(0, await importer.ImportAsync(instrument, history, clock.Now, CancellationToken.None));
            var candle = await db.Candles.SingleAsync(x => x.InstrumentId == instrument.Id);
            Assert.Equal("Upstox", candle.Source); Assert.Equal(200, candle.Volume);
        }
        Assert.Equal(2, primary.QuoteCalls); Assert.Equal("Upstox", gateway.Source);
        Assert.Equal(0, handler.QuoteCalls);
        foreach (var market in new[] { "NIFTY", "SENSEX" })
        {
            var chain = await gateway.GetOptionChainAsync(new(market == "SENSEX" ? "BSE" : "NSE", market, new(2026, 11, 24)), CancellationToken.None);
            Assert.StartsWith(market, Assert.Single(chain.Strikes).Call!.TradingSymbol, StringComparison.Ordinal);
        }
        using var restarted = new PaperDataSource(scopes, clock);
        await restarted.InitializeAsync(CancellationToken.None);
        Assert.Equal("Upstox", restarted.Source);
        primary.Available = true;
        // Groww is responsive again but the durable route is still Upstox.
        // Cash and futures must both use the selected source before failback.
        var pinned = new PaperMarketDataGateway(primary, client, restarted, clock);
        var readsBefore = primary.HistoryCalls;
        foreach (var item in instruments.Where(i => i.Type is InstrumentType.Index or InstrumentType.Future))
        {
            var result = await pinned.GetHistoricalCandlesAsync(new(item.Exchange,
                item.Type == InstrumentType.Index ? "CASH" : "FNO", item.GrowwSymbol!,
                clock.Now.AddMinutes(-2), clock.Now, "1minute"), CancellationToken.None);
            Assert.Equal("Upstox", result.Source);
            Assert.Single(result.Candles);
        }
        Assert.Equal(readsBefore, primary.HistoryCalls);
        using var continuity = new PaperDataContinuityService(client, primary, restarted, scopes,
            new GrowwQuoteNormalizer(), clock, NullLogger<PaperDataContinuityService>.Instance);
        primary.ChainUnavailable = true;
        var stages = new List<string>();
        await continuity.WarmAsync("SENSEX", false, CancellationToken.None, stages.Add);
        Assert.DoesNotContain("FNOHistory", stages);
        Assert.DoesNotContain("FNOQuote", stages);
        Assert.Contains("OptionBooks", stages);
        Assert.Contains("OptionIdentities", stages);
        Assert.DoesNotContain("OptionChain", stages);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            Assert.Equal(1, await db.MarketObservations.CountAsync(x => x.Source == "Groww"));
            Assert.Equal(1, await db.Candles.CountAsync(x => x.Source == "Groww"));
            Assert.Equal(8, await db.Candles.CountAsync(x => x.Source == "Upstox"));
        }
        await restarted.UsePrimaryAsync("SENSEX", CancellationToken.None);
        stages.Clear();
        await continuity.WarmAsync("NIFTY", false, CancellationToken.None, stages.Add);
        Assert.DoesNotContain("OptionChain", stages);
        Assert.Contains("OptionBooks", stages);
        Assert.DoesNotContain("OptionIdentities", stages); // Nifty must still probe the held instrument.
        primary.ChainUnavailable = false;
        Assert.Contains("FNOHistory", stages);
        Assert.Contains("FNOQuote", stages);
        Assert.Contains(niftyCall.TradingSymbol, primary.QuotedSymbols);
        Assert.Equal("Groww", restarted.GetSource("sensex"));
        Assert.Equal("Upstox", restarted.GetSource("nifty"));
        using var secondRestart = new PaperDataSource(scopes, clock);
        await secondRestart.InitializeAsync(CancellationToken.None);
        Assert.Equal("Groww", secondRestart.GetSource("SENSEX"));
        Assert.Equal("Upstox", secondRestart.GetSource("NIFTY"));
        var sensexId = instruments.Single(x => x.TradingSymbol == "SENSEX").Id;
        Assert.Equal("Groww", secondRestart.GetSource(sensexId));
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            Assert.False(await db.ApplicationSettings.AnyAsync(x => x.Key == PaperDataSource.SettingKey));
            Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
            Assert.Empty(await db.BrokerAccessTokenSecrets.ToArrayAsync());
        }
        var freshGateway = new PaperMarketDataGateway(primary, client, restarted, clock);
        const string futureSymbol = "SENSEX26NOV100FUT";
        primary.MissingDepth = true;
        Assert.Equal("Upstox", (await freshGateway.ReadSensexSupplementAsync(futureSymbol, default)).Source);
        Assert.Equal("Groww", restarted.GetSource("SENSEX"));
        Assert.Equal("Upstox", restarted.GetSource("NIFTY"));
        primary.MissingDepth = false;
        // Exercise the actual uncached HTTP quote path, then bidirectional failover.
        var uncachedCall = instruments.Single(x => x.Type == InstrumentType.CallOption && x.TradingSymbol.StartsWith("NIFTY", StringComparison.Ordinal));
        var uncachedRequest = new GrowwQuoteRequest("NSE", "FNO", uncachedCall.TradingSymbol);
        clock.Now = clock.Now.AddSeconds(6);
        var fetched = await freshGateway.GetQuoteAsync(uncachedRequest, CancellationToken.None);
        Assert.Equal("Upstox", fetched.Source);
        Assert.Equal(500, fetched.BidQuantity);
        Assert.Equal(1, handler.QuoteCalls);
        clock.Now = clock.Now.AddSeconds(6);
        restarted.RecordReady("NIFTY", "Groww");
        handler.QuoteFailure = true;
        Assert.Equal("Groww", (await freshGateway.GetQuoteAsync(uncachedRequest, CancellationToken.None)).Source);
        Assert.Equal("Groww", restarted.GetSource("NIFTY"));
        Assert.Equal("Groww", restarted.GetSource("SENSEX")); // Independent routing.
        handler.QuoteFailure = false;
        primary.MissingDepth = true;
        clock.Now = clock.Now.AddSeconds(6);
        Assert.Equal("Upstox", (await freshGateway.GetQuoteAsync(uncachedRequest, CancellationToken.None)).Source);
        Assert.Equal("Upstox", restarted.GetSource("NIFTY"));
        primary.MissingDepth = false;
        primary.Available = false;
        handler.QuoteFailure = true;
        clock.Now = clock.Now.AddSeconds(6);
        await Assert.ThrowsAsync<GrowwApiException>(() => freshGateway.GetQuoteAsync(uncachedRequest, CancellationToken.None));
        Assert.Equal("Upstox", restarted.GetSource("NIFTY")); // No stale quote or fabricated healthy route.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => freshGateway.GetQuoteAsync(uncachedRequest, cancelled.Token));
        await restarted.UseBackupAsync("SENSEX", default);
        restarted.RecordReady("SENSEX", "Groww");
        primary.Available = true;
        Assert.Equal("Groww", (await freshGateway.ReadSensexSupplementAsync(futureSymbol, default)).Source);
        Assert.Equal("Upstox", restarted.GetSource("SENSEX"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            freshGateway.ReadSensexSupplementAsync(futureSymbol, cancelled.Token));
        await restarted.UsePrimaryAsync("SENSEX", default);
        primary.Available = false;
        // Routing and failures must not fill, resubmit, close or reset an existing order.
        Assert.Equal(partialEntry, await paperBroker.SubmitAsync(orderRequest, CancellationToken.None));
        var restoredBroker = new PaperBrokerGateway(new PaperBrokerStateStore(), provider.GetRequiredService<IPaperBrokerJournal>(), clock);
        Assert.Equal(partialEntry, await restoredBroker.GetOrderAsync(orderRequest.ClientReference, CancellationToken.None));
        var position = Assert.Single(await restoredBroker.GetPositionsAsync(CancellationToken.None));
        Assert.Equal(20, position.Quantity);
        Assert.Equal(100m, position.AverageEntryPrice);
        primary.Available = true;
        primary.StaleHistory = true;
        foreach (var market in new[] { "NIFTY", "SENSEX" })
        {
            await restarted.UsePrimaryAsync(market, CancellationToken.None);
            var future = instruments.Single(x => x.Type == InstrumentType.Future &&
                x.TradingSymbol.StartsWith(market, StringComparison.Ordinal));
            var history = await freshGateway.GetHistoricalCandlesAsync(new(future.Exchange, "FNO", future.GrowwSymbol!,
                clock.Now.AddMinutes(-2), clock.Now, "1minute"), CancellationToken.None);
            Assert.Equal("Upstox", history.Source);
            Assert.Equal("Upstox", restarted.GetSource(market));
        }
        handler.StaleHistory = true;
        clock.Now = clock.Now.AddSeconds(16); // Expire the native-history cache.
        foreach (var market in new[] { "NIFTY", "SENSEX" })
        {
            var future = instruments.Single(x => x.Type == InstrumentType.Future &&
                x.TradingSymbol.StartsWith(market, StringComparison.Ordinal));
            var request = new GrowwHistoricalCandleRequest(future.Exchange, "FNO", future.GrowwSymbol!,
                clock.Now.AddMinutes(-2), clock.Now, "1minute");
            await Assert.ThrowsAsync<GrowwApiException>(() => freshGateway.GetHistoricalCandlesAsync(request, CancellationToken.None));
            Assert.Equal("Upstox", restarted.GetSource(market));
            primary.StaleHistory = false;
            restarted.RecordReady(market, "Groww");
            Assert.Equal("Groww", (await freshGateway.GetHistoricalCandlesAsync(request, CancellationToken.None)).Source);
            Assert.Equal("Groww", restarted.GetSource(market));
            primary.StaleHistory = true;
        }
        Assert.Equal(partialEntry, await restoredBroker.GetOrderAsync(orderRequest.ClientReference, CancellationToken.None));
        primary.Available = false;
        await Assert.ThrowsAsync<GrowwApiException>(() => freshGateway.GetUserProfileAsync(CancellationToken.None));
        handler.StaleHistory = false;
        await VerifyNativeBackupMinutesAsync(scopes, restarted, freshGateway, primary, clock);
        clock.Now = clock.Now.AddDays(1);
        await restarted.InitializeAsync(CancellationToken.None);
        Assert.Equal("Groww", restarted.Source);
        await VerifyRouteIsolationAsync(restarted, primary, freshGateway, pause, instruments);
        Assert.All(handler.Methods, method => Assert.Equal(HttpMethod.Get, method));
        await VerifyMinuteIsolationAsync(scopes, primary, clock);
        await VerifyDecisionHandoffAsync(scopes, clock);
    }

    private static async Task VerifyDecisionHandoffAsync(IServiceScopeFactory scopes, Clock clock)
    {
        // The preceding last-candle test leaves its clock at 15:30 IST.
        // Start an independent in-session example at 11:30 IST the next day.
        var end = new DateTimeOffset(clock.Now.UtcDateTime.Date.AddDays(1).AddHours(6), TimeSpan.Zero);
        clock.Now = end.AddMilliseconds(320);
        using var route = new PaperDataSource(scopes, clock);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await route.UseBackupAsync("SENSEX", cancel.Token);
        await route.UseBackupAsync("NIFTY", cancel.Token);
        var feed = new NiftyDecisionFeed(clock, route);
        var groww = feed.For("Groww");
        var future = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26NOVFUT",
            InstrumentSegment.FuturesAndOptions, InstrumentType.Future, end);
        future.UpdateBrokerMetadata("321", "NSE-NIFTY26NOVFUT", new(2026,11,24), null, 65, 5);
        groww.Track(future);
        groww.Bind("NSE_FO|321");
        for (var i = -1; i < 60; i++)
        {
            var t = end.AddMinutes(-1).AddSeconds(i);
            groww.Print(NiftyDecisionFeed.CashKey, t, t, 24000, null);
            groww.Print(NiftyDecisionFeed.SensexKey, t, t, 80000, null);
            groww.Print("NSE_FO|321", t, t, 24100, 1000 + i);
        }
        groww.ObserveSpot(end, clock.Now, 24001);
        Assert.Null(feed.Standby(true, "Upstox", end));
        route.RecordReady("SENSEX", "Groww");
        route.RecordReady("NIFTY", "Groww");
        feed.WakeStandby(end);
        Assert.True(await feed.WaitSensexAsync(cancel.Token));
        Assert.True(await feed.WaitAsync(cancel.Token));
        Assert.True(await feed.HandoffAsync(true, "Upstox", end, cancel.Token));
        Assert.Equal("Upstox", route.Source);
        Assert.True(await feed.HandoffAsync(false, "Upstox", end, cancel.Token));
        using var restored = new PaperDataSource(scopes, clock);
        await restored.InitializeAsync(cancel.Token);
        Assert.Equal("Groww", restored.Source);
        Assert.Equal("Groww", restored.GetSource("sensex"));
        var checks = 0;
        Assert.False(await restored.HandoffAsync("SENSEX", "Upstox", () => ++checks == 1, cancel.Token));
        Assert.Equal("Groww", restored.GetSource("sensex"));
    }

    private static async Task VerifyNativeBackupMinutesAsync(IServiceScopeFactory scopes, PaperDataSource state,
        PaperMarketDataGateway gateway, FailedPrimary primary, Clock clock)
    {
        var close = NiftyClosedMinuteRefresh.CloseAt(clock.Now).AddMinutes(1);
        clock.Now = close.AddSeconds(2);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var market in new[] { "nifty", "sensex" })
            await state.UseBackupAsync(market, limit.Token);
        var timing = new NativeMinuteTimings(clock);
        var config = Microsoft.Extensions.Options.Options.Create(new LiveNiftyOptions { Enabled = true });
        using var worker = new GrowwSensexFuturesMarketDataService(scopes, gateway, new GrowwQuoteNormalizer(),
            config, clock, NullLogger<GrowwSensexFuturesMarketDataService>.Instance, timing);
        await worker.StartAsync(limit.Token);
        try
        {
            foreach (var market in new[] { "nifty", "sensex" })
            {
                while (timing.Read(market, "Upstox", close)?.Stage != "HistoryReadyWithinDeadline")
                    await Task.Delay(50,limit.Token);
                var trace = timing.Read(market, "Upstox", close)!;
                Assert.False(trace.First.ProviderMismatch);
                Assert.Null(trace.Retry);
                Assert.Equal("Upstox",state.GetSource(market));
            }
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var saved = await db.Candles.Where(c => c.Source == "Upstox" && c.OpenTimeUtc == close.AddMinutes(-1))
                .Join(db.Instruments, c => c.InstrumentId, i => i.Id, (_, i) => i.TradingSymbol)
                .ToArrayAsync(limit.Token);
            Assert.Equal(["NIFTY","NIFTY26NOV100FUT","SENSEX","SENSEX26NOV100FUT"],saved.Order(StringComparer.Ordinal));

            // Both markets start the next close on a broken primary. Hold quote
            // requests so only the history request can trigger the failover.
            primary.HoldQuotes = true;
            foreach (var market in new[] { "nifty", "sensex" })
                await state.UsePrimaryAsync(market, limit.Token);
            var rollover = close.AddMinutes(1);
            clock.Now = rollover.AddSeconds(2);
            foreach (var market in new[] { "nifty", "sensex" })
            {
                while (timing.Read(market, "Upstox", rollover)?.Stage != "HistoryReadyWithinDeadline")
                    await Task.Delay(50,limit.Token);
                Assert.Equal("ProviderChanged",timing.Read(market,"Groww",rollover)?.Stage);
                var recovered = timing.Read(market,"Upstox",rollover)!;
                Assert.Equal("ProviderChanged",recovered.OtherOutcome);
                Assert.True(recovered.First.CurrentSpot);
                Assert.True(recovered.First.CurrentFuture);
                Assert.Equal("Upstox",state.GetSource(market));
            }
            primary.HoldQuotes = false;
            var recoveredPair = await db.Candles.Where(c => c.OpenTimeUtc == close)
                .Select(c => c.Source).ToArrayAsync(limit.Token);
            Assert.Equal(["Upstox","Upstox","Upstox","Upstox"],recoveredPair);
            Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync(limit.Token));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private sealed class RouteSavePause : SaveChangesInterceptor
    {
        public bool Enabled;
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Enabled)
            {
                Blocked.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private static async Task VerifyRouteIsolationAsync(PaperDataSource state, FailedPrimary primary,
        PaperMarketDataGateway gateway, RouteSavePause pause, List<Instrument> instruments)
    {
        primary.Available = true;
        primary.MissingDepth = false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        pause.Enabled = true;
        var switching = state.UseBackupAsync("sensex", limit.Token);
        try
        {
            await pause.Blocked.Task.WaitAsync(limit.Token);
            var sameMarket = state.EnsureMarketAsync("SENSEX", limit.Token);
            Assert.False(sameMarket.IsCompleted);
            Assert.Equal("Groww", state.GetSource("sensex"));
            foreach (var symbol in new[] { "NIFTY" })
            {
                var index = instruments.Single(i => i.TradingSymbol == symbol);
                var quote = await gateway.GetQuoteAsync(new(index.Exchange, "CASH", symbol), limit.Token);
                Assert.Equal("Groww", quote.Source);
            }
            Assert.False(sameMarket.IsCompleted);
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            var queued = state.UseBackupAsync("nifty", cancelled.Token);
            var queuedRead = state.EnsureMarketAsync("NIFTY", limit.Token);
            Assert.False(queuedRead.IsCompleted);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            await state.EnsureMarketAsync("nifty", limit.Token);
            Assert.Equal("Groww", state.GetSource("nifty"));
            pause.Resume.TrySetResult();
            await sameMarket;
            await queuedRead;
            Assert.Equal("Upstox", state.GetSource("SENSEX"));
        }
        finally
        {
            pause.Enabled = false;
            pause.Resume.TrySetResult();
            await switching;
        }
    }

    private static async Task VerifyMinuteIsolationAsync(IServiceScopeFactory scopes, FailedPrimary primary, Clock clock)
    {
        var close = NiftyClosedMinuteRefresh.CloseAt(clock.Now);
        clock.Now = close.AddSeconds(2);
        primary.Available = true;
        primary.StaleHistory = false;
        primary.HoldQuotes = true;
        var timing = new NativeMinuteTimings(clock);
        var config = Microsoft.Extensions.Options.Options.Create(new LiveNiftyOptions { Enabled = true });
        using var ticker = new GrowwNiftyFuturesMarketDataService(scopes, primary, new GrowwQuoteNormalizer(),
            config, new FuturesFeedHealthMonitor(), clock, NullLogger<GrowwNiftyFuturesMarketDataService>.Instance);
        using var worker = new GrowwSensexFuturesMarketDataService(scopes, primary, new GrowwQuoteNormalizer(),
            config, clock, NullLogger<GrowwSensexFuturesMarketDataService>.Instance, timing);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ticker.StartAsync(limit.Token);
        await worker.StartAsync(limit.Token);
        try
        {
            var markets = new[] { "nifty", "sensex" };
            while (primary.BlockedQuotes.Count < markets.Length ||
                   markets.Any(m => timing.Read(m, "Groww", close)?.Stage != "HistoryReadyWithinDeadline"))
                await Task.Delay(50, limit.Token);
            Assert.Equal(["NIFTY26NOV100FUT", "SENSEX26NOV100FUT"],
                primary.BlockedQuotes.Keys.Order(StringComparer.Ordinal));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var symbols = await db.Candles.Where(c => c.Source == "Groww" && c.OpenTimeUtc == close.AddMinutes(-1))
                .Join(db.Instruments, c => c.InstrumentId, i => i.Id, (_, i) => i.TradingSymbol)
                .ToArrayAsync(limit.Token);
            Assert.Equal(["NIFTY","NIFTY26NOV100FUT","SENSEX","SENSEX26NOV100FUT"],
                symbols.Order(StringComparer.Ordinal));
            // A working startup minute is not evidence that a later stall is covered.
            var next = close.AddMinutes(1);
            clock.Now = next.AddSeconds(2);
            while (markets.Any(m => timing.Read(m, "Groww", next)?.Stage != "HistoryReadyWithinDeadline"))
                await Task.Delay(50, limit.Token);
            var ordinary = await db.Candles.Where(c => c.Source == "Groww" && c.OpenTimeUtc == close)
                .Join(db.Instruments, c => c.InstrumentId, i => i.Id, (_, i) => i.TradingSymbol)
                .ToArrayAsync(limit.Token);
            Assert.Equal(["NIFTY","NIFTY26NOV100FUT","SENSEX","SENSEX26NOV100FUT"],
                ordinary.Order(StringComparer.Ordinal));
            Assert.Equal(["BSE-SENSEX","NSE-NIFTY"], primary.CashRepairs
                .Where(x => x.StartUtc == close).Select(x => x.GrowwSymbol).Order(StringComparer.Ordinal));

            // Existing Nifty cash needs no read. A same-minute Upstox row does
            // not satisfy Sensex on Groww; reject a stale repair and retry.
            var other = next.AddMinutes(1);
            var indexes = await db.Instruments.Where(i => i.Type == InstrumentType.Index).ToArrayAsync(limit.Token);
            foreach (var index in indexes)
                db.Candles.Add(new Candle(Guid.NewGuid(),index.Id,next,60,100,110,90,107,0,
                    index.TradingSymbol == "NIFTY" ? "Groww" : "Upstox"));
            await db.SaveChangesAsync(limit.Token);
            primary.StaleCash = true;
            clock.Now = other.AddSeconds(2);
            while (timing.Read("nifty","Groww",other)?.Stage != "HistoryReadyWithinDeadline" ||
                   timing.Read("sensex","Groww",other)?.Stage != "LatestIndexBarMissing")
                await Task.Delay(50,limit.Token);
            Assert.Equal("BSE-SENSEX",Assert.Single(primary.CashRepairs, x => x.StartUtc == next).GrowwSymbol);
            var sensexId = indexes.Single(x => x.TradingSymbol == "SENSEX").Id;
            Assert.False(await db.Candles.AnyAsync(c => c.OpenTimeUtc == next && c.Source == "Groww" &&
                c.InstrumentId == sensexId,limit.Token));
            primary.StaleCash = false;
            clock.Now = other.AddSeconds(6);
            while (timing.Read("sensex","Groww",other)?.Stage != "HistoryReadyWithinDeadline")
                await Task.Delay(50,limit.Token);
            Assert.True(timing.Read("sensex","Groww",other)?.Retry?.CurrentSpot);
            Assert.Equal(["BSE-SENSEX","BSE-SENSEX"],primary.CashRepairs
                .Where(x => x.StartUtc == next).Select(x => x.GrowwSymbol));
            var prices = await db.Candles.AsNoTracking().Where(c => c.OpenTimeUtc == next)
                .Join(db.Instruments.Where(i => i.Type == InstrumentType.Index), c => c.InstrumentId,
                    i => i.Id, (c,i) => c.Close).ToArrayAsync(limit.Token);
            Assert.Equal([105m,107m,107m],prices.Order());
            // A futures timeout must not swallow that minute's valid cash bar,
            // delay Nifty or cause duplicate candles when the future recovers.
            var quiet = other.AddMinutes(1);
            primary.SensexFutureTimeout = true;
            clock.Now = quiet.AddSeconds(2);
            while (timing.Read("sensex","Groww",quiet)?.First.Failure != "FuturesHistoryTimeout" ||
                   timing.Read("sensex","Groww",quiet)?.First.CurrentSpot is null ||
                   timing.Read("nifty","Groww",quiet)?.Stage != "HistoryReadyWithinDeadline")
                await Task.Delay(50, limit.Token);
            Assert.True(timing.Read("sensex","Groww",quiet)?.First.CurrentSpot);
            var recoveredSpot = db.Candles.Where(c => c.OpenTimeUtc == other &&
                c.Source == "Groww" && c.InstrumentId == sensexId);
            Assert.Single(await recoveredSpot.ToArrayAsync(limit.Token));
            primary.SensexFutureTimeout = false;
            clock.Now = quiet.AddSeconds(6);
            while (timing.Read("sensex","Groww",quiet)?.Retry?.CurrentFuture != true)
                await Task.Delay(50,limit.Token);
            Assert.Single(await recoveredSpot.ToArrayAsync(limit.Token));
            // The quote loops are still stalled. Advance to 15:30:02 IST: both native
            // series for every market should include the last actual minute of the day.
            var end = new DateTimeOffset(close.UtcDateTime.Date.AddHours(10), TimeSpan.Zero);
            clock.Now = end.AddSeconds(2);
            while (markets.Any(m => timing.Read(m, "Groww", end)?.Stage != "HistoryReadyWithinDeadline"))
                await Task.Delay(50, limit.Token);
            var final = await db.Candles.Where(c => c.Source == "Groww" && c.OpenTimeUtc == end.AddMinutes(-1))
                .Join(db.Instruments, c => c.InstrumentId, i => i.Id, (_, i) => i.TradingSymbol)
                .ToArrayAsync(limit.Token);
            Assert.Equal(["NIFTY", "NIFTY26NOV100FUT", "SENSEX", "SENSEX26NOV100FUT"],
                final.Order(StringComparer.Ordinal));
            Assert.False(await db.Candles.AnyAsync(c => c.OpenTimeUtc >= end, limit.Token));
            Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync(limit.Token));
        }
        finally
        {
            await Task.WhenAll(ticker.StopAsync(CancellationToken.None), worker.StopAsync(CancellationToken.None));
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 16, 5, 30, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    { public HttpClient CreateClient(string name) => new(handler, false); }
    private sealed class DataHandler(Clock clock, List<object> catalog, List<Instrument> instruments) : HttpMessageHandler
    {
        public int QuoteCalls;
        public bool QuoteFailure;
        public DateTimeOffset? HistoricalMinute;
        public bool StaleHistory;
        public System.Collections.Concurrent.ConcurrentQueue<HttpMethod> Methods { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Enqueue(request.Method);
            var uri = request.RequestUri!;
            if (uri.Host == "assets.upstox.com")
            {
                using var stream = new MemoryStream();
                using (var gzip = new GZipStream(stream, CompressionMode.Compress, true))
                    gzip.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(catalog)));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) });
            }
            Assert.Equal("api.upstox.com", uri.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            object payload;
            if (uri.AbsolutePath.StartsWith("/v3/historical-candle/", StringComparison.Ordinal))
                payload = new { status = "success", data = new { candles = new object[][] {
                    [(HistoricalMinute ?? DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds() / 60 * 60).AddMinutes(StaleHistory ? -10 : -1))
                        .ToOffset(TimeSpan.FromHours(5.5)).ToString("O", CultureInfo.InvariantCulture), 100, 110, 90, 105, 200, 100] } } };
            else if (uri.AbsolutePath == "/v2/option/chain")
            {
                var query = Uri.UnescapeDataString(uri.Query);
                var market = query.Contains("SENSEX", StringComparison.Ordinal) ? "SENSEX" : "NIFTY";
                var option = instruments.Single(x => x.Type == InstrumentType.CallOption && x.TradingSymbol.StartsWith(market, StringComparison.Ordinal));
                payload = new { status = "success", data = new[] { new { underlying_key = UpstoxReplayBackupCapture.IndexKey(market),
                    expiry = "2026-11-24", strike_price = 100, underlying_spot_price = 100,
                    call_options = new { instrument_key = option.Exchange + "_FO|" + option.ExchangeToken,
                        market_data = new { ltp = 100, oi = 1000, volume = 2000 }, option_greeks = new { delta = .5, gamma = .01, theta = -.1, vega = .2, iv = 20 } } } } };
            }
            else if (uri.AbsolutePath == "/v3/market-quote/quotes")
            {
                QuoteCalls++;
                if (QuoteFailure) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                payload = new { status = "success", data = instruments.Where(x => x.Type != InstrumentType.Index)
                    .ToDictionary(x => x.Exchange + "_FO|" + x.ExchangeToken, x => new {
                        instrument_token = x.Exchange + "_FO|" + x.ExchangeToken,
                        timestamp = clock.Now.ToString("O", CultureInfo.InvariantCulture),
                        last_trade_time = clock.Now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                        last_price = 100, volume = 1000, oi = 200,
                        depth = new { buy = new[] { new { price = 99, quantity = 500 } }, sell = new[] { new { price = 101, quantity = 600 } } }
                    }) };
            }
            else throw new InvalidOperationException("Unexpected endpoint.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload)) });
        }
    }
    private sealed class FailedPrimary(Clock clock, List<Instrument> instruments) : IGrowwReadOnlyGateway
    {
        public bool HoldQuotes;
        public bool StaleCash;
        public System.Collections.Concurrent.ConcurrentQueue<GrowwHistoricalCandleRequest> CashRepairs { get; } = new();
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> BlockedQuotes { get; } = new();
        public int QuoteCalls;
        public bool Available;
        public bool MissingDepth;
        public bool SensexFutureTimeout;
        public int HistoryCalls;
        public DateTimeOffset? HistoricalMinute;
        public bool StaleHistory;
        public List<string> QuotedSymbols { get; } = [];
        private static GrowwApiException Outage() => new("Primary authentication unavailable", "AUTH", 429);
        public Task<GrowwQuote> GetQuoteAsync(GrowwQuoteRequest request, CancellationToken token)
        {
            if (HoldQuotes)
            {
                BlockedQuotes[request.TradingSymbol] = true;
                return new TaskCompletionSource<GrowwQuote>().Task.WaitAsync(token);
            }
            QuoteCalls++;
            QuotedSymbols.Add(request.TradingSymbol);
            if (!Available) throw Outage();
            return Task.FromResult(new GrowwQuote(100, clock.Now.ToUnixTimeMilliseconds(), 99, MissingDepth ? 0 : 500, 101, 600, 1000, 200, null));
        }
        public Task<GrowwHistoricalCandles> GetHistoricalCandlesAsync(GrowwHistoricalCandleRequest request, CancellationToken token)
        {
            if (!Available) throw Outage();
            if (SensexFutureTimeout && request.Exchange == "BSE" && request.Segment == "FNO")
                throw new TimeoutException("Optional future unavailable");
            HistoryCalls++;
            var closed = HoldQuotes ? NiftyClosedMinuteRefresh.CloseAt(clock.Now) : clock.Now;
            if (request.Segment == "CASH" && request.StartUtc == closed.AddMinutes(-1))
                CashRepairs.Enqueue(request);
            var stale = StaleHistory || StaleCash && request.Segment == "CASH";
            return Task.FromResult(new GrowwHistoricalCandles([new((HistoricalMinute ?? closed.AddMinutes(stale ? -10 : -1)).ToOffset(TimeSpan.FromHours(5.5))
                .ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), 100, 110, 90, 105, 200, 100)], 105, 1));
        }
        public bool ChainUnavailable { get; set; }
        public Task<GrowwOptionChain> GetOptionChainAsync(GrowwOptionChainRequest request, CancellationToken token)
        {
            if (!Available || ChainUnavailable) throw Outage();
            GrowwOptionContract Contract(InstrumentType type) => new(instruments.Single(x => x.Type == type &&
                x.TradingSymbol.StartsWith(request.Underlying, StringComparison.Ordinal)).TradingSymbol, 100, 1000, 2000, null);
            return Task.FromResult(new GrowwOptionChain(100, [new(100, Contract(InstrumentType.CallOption), Contract(InstrumentType.PutOption))]));
        }
        public Task<GrowwUserProfile> GetUserProfileAsync(CancellationToken token) => throw Outage();
        public Task<IReadOnlyList<GrowwPosition>> GetPositionsAsync(string segment, CancellationToken token) => throw Outage();
        public Task<IReadOnlyList<GrowwInstrumentRecord>> GetInstrumentMasterAsync(CancellationToken token) => throw Outage();
        public Task<IReadOnlyList<DateOnly>> GetHistoricalExpiriesAsync(string exchange, string underlyingSymbol, int year, int? month, CancellationToken token) => throw Outage();
        public Task<IReadOnlyList<string>> GetHistoricalContractsAsync(string exchange, string underlyingSymbol, DateOnly expiryDate, CancellationToken token) => throw Outage();
    }
}
