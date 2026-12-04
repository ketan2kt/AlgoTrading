using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;
using TradingSystem.Application.Auditing;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace TradingSystem.IntegrationTests;

public sealed class FastPositionProtectionTests(ITestOutputHelper output)
{
    [DockerFact]
    public async Task BlockedSensexEntryDoesNotStopBankNiftyOrNiftyAndRecoversSafely()
        => await VerifyEntryIsolationAsync(1, "sensex", "bank-nifty");

    [DockerFact]
    public async Task BlockedBankNiftyEntryDoesNotStopSensexOrNiftyAndRecoversSafely()
        => await VerifyEntryIsolationAsync(2, "bank-nifty", "sensex");

    private static async Task VerifyEntryIsolationAsync(int blockedCall, string blocked, string other)
    {
        await using var f = await Fixture.CreateAsync();
        f.Lots.BlockedCall = blockedCall;
        await f.Markets.StartAsync(default);
        await f.Lots.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Nifty.StartAsync(default);
        try
        {
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                var recorded = await f.RecordedRegularMarketsAsync();
                if (recorded.Contains(other) && recorded.Contains("nifty"))
                {
                    Assert.DoesNotContain(blocked, recorded);
                    break;
                }
                Assert.True(DateTime.UtcNow < limit, "A slow market blocked another market's actual engine loop.");
                await Task.Delay(25);
            }
            f.Lots.Release.TrySetResult();
            limit = DateTime.UtcNow.AddSeconds(5);
            while (!(await f.RecordedRegularMarketsAsync()).Contains(blocked))
            {
                Assert.True(DateTime.UtcNow < limit, "Blocked market failed to resume.");
                await Task.Delay(25);
            }
            await using var scope = f.Services.CreateAsyncScope();
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<TradingDbContext>().MarketPaperPositions.ToArrayAsync());
            Assert.Empty(f.Journal.Records);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Task.WhenAll(f.Nifty.StopAsync(stop.Token), f.Markets.StopAsync(stop.Token));
        }
        await f.VerifyRegularIntegrityAsync();
    }

    private sealed class Lots : ITradingLotConfigurationService
    {
        public int BlockedCall;
        private int calls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<TradingLotConfiguration> GetAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == BlockedCall)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return TradingLotConfiguration.Default;
        }
        public Task<TradingLotConfiguration> SetAsync(int niftyLots, int sensexLots, string actor, CancellationToken token)
            => throw new NotSupportedException();
        public Task<TradingLotConfiguration> SetAsync(int niftyLots, int sensexLots, int bankNiftyLots, string actor, CancellationToken token)
            => throw new NotSupportedException();
    }
    [DockerFact]
    public async Task DisplayValuationTracksCachedQuotesForAllThreeWithoutMutatingTradingPositions()
    {
        await using var f = await Fixture.CreateAsync();
        foreach (var market in new[] { "nifty", "sensex", "bank-nifty" })
        {
            var (position, option) = await f.AddMarketAsync(market);
            await using (var scope = f.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var stored = await db.MarketPaperPositions.SingleAsync(x => x.Id == position.Id);
                stored.TakePartial(120,60,100,f.Clock.Now);stored.Mark(95,90,f.Clock.Now);
                await db.SaveChangesAsync();
            }
            f.Observe(option,110,109);
            await using var readScope = f.Services.CreateAsyncScope();
            var readDb = readScope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var reader = new WorkspaceValuationReader(readDb,f.Quotes,f.Clock,Options.Create(new AutomatedPaperTradingOptions()));
            var value = (await reader.GetAsync(market,default)).Positions.Single(x=>x.TradeId==position.Id);
            Assert.Equal(110,value.Price);Assert.Equal(2100,value.Pnl!.Gross);Assert.Equal("Fresh",value.Quote.Status);
            Assert.Equal(f.Clock.Now.AddMilliseconds(-500),value.Quote.SourceAtUtc);
            var unchanged=await readDb.MarketPaperPositions.AsNoTracking().SingleAsync(x=>x.Id==position.Id);
            Assert.Equal(95,unchanged.CurrentPrice);Assert.Equal(90,unchanged.StopLoss);Assert.Equal(90,unchanged.RemainingQuantity);
            f.Clock.Now=f.Clock.Now.AddSeconds(5);
            var stale=(await reader.GetAsync(market,default)).Positions.Single(x=>x.TradeId==position.Id);
            Assert.Equal("Stale",stale.Quote.Status);Assert.Null(stale.Pnl);Assert.Null(stale.Price);
            Assert.Equal(value.Quote.SourceAtUtc,stale.Quote.SourceAtUtc);
            unchanged.Close(100,50,"StopLossHit",f.Clock.Now);
            await using(var closeScope=f.Services.CreateAsyncScope())
            {
                var db=closeScope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var stored=await db.MarketPaperPositions.SingleAsync(x=>x.Id==position.Id);
                stored.Close(100,50,"StopLossHit",f.Clock.Now);await db.SaveChangesAsync();
            }
            var closed=(await reader.GetAsync(market,default)).Positions.Single(x=>x.TradeId==position.Id);
            Assert.NotNull(closed.ClosedAtUtc);Assert.Null(closed.Pnl);
        }
        Assert.Empty(f.Journal.Records);
    }

    [DockerFact]
    public async Task NiftyDisplayUsesAuthoritativePartialAndAddOnFillsAndCannotReopenAnExit()
    {
        await using var f=await Fixture.CreateAsync();
        var (signal,option)=await f.AddNiftyAsync();
        await f.AddFillAsync(new($"{signal.Id:N}-PARTIAL",option.Id,Direction.Sell,260,120));
        await f.AddFillAsync(new($"{signal.Id:N}-ADDON",option.Id,Direction.Buy,130,105));
        await using var scope=f.Services.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        foreach(var row in f.Journal.Records)
            db.PaperBrokerEvents.Add(new(row.Id,row.Sequence,row.EventType,row.ClientReference,row.PayloadJson,row.OccurredAtUtc));
        var seq=f.Journal.Records.Max(x=>x.Sequence);
        await db.SaveChangesAsync();f.Observe(option,115,114);
        var reader=new WorkspaceValuationReader(db,f.Quotes,f.Clock,Options.Create(new AutomatedPaperTradingOptions()));
        var value=(await reader.GetAsync("nifty",default)).Positions.Single(x=>x.TradeId==signal.Id);
        Assert.Equal(780,value.Quantity);Assert.Equal(12350,value.Pnl!.Gross);
        Assert.Equal(value.Pnl.Gross-value.Pnl.Costs,value.Pnl.Net);
        await f.AddFillAsync(new($"{signal.Id:N}-EXIT",option.Id,Direction.Sell,520,113));
        foreach(var row in f.Journal.Records.Where(x=>x.Sequence>seq))
            db.PaperBrokerEvents.Add(new(row.Id,row.Sequence,row.EventType,row.ClientReference,row.PayloadJson,row.OccurredAtUtc));
        await db.SaveChangesAsync();
        var closed=(await reader.GetAsync("nifty",default)).Positions.Single(x=>x.TradeId==signal.Id);
        Assert.NotNull(closed.ClosedAtUtc);Assert.Null(closed.Pnl);Assert.Null(closed.Price);
        Assert.Empty(await db.PaperTradeResults.ToArrayAsync()); // Presentation did not fabricate a result.
    }
    [DockerFact]
    public async Task Dec4BankRunnerClosesOnSavedUpstoxCrossingWhileSlowAnalysisCannotResurrectIt()
    {
        await using var f = await Fixture.CreateAsync();
        var (position, option) = await f.AddMarketAsync("bank-nifty", actual: true);
        await using var stale = f.Services.CreateAsyncScope();
        var staleDb = stale.ServiceProvider.GetRequiredService<TradingDbContext>();
        var analysed = await staleDb.MarketPaperPositions.SingleAsync(x => x.Id == position.Id);
        f.Observe(option, 1383.85m, 1377.4m);
        await f.Markets.ProtectCommittedStopsAsync("bank-nifty", default);
        await using (var scope = f.Services.CreateAsyncScope())
            Assert.Equal("Active", (await scope.ServiceProvider.GetRequiredService<TradingDbContext>().MarketPaperPositions.SingleAsync()).Status);
        // Actual saved Upstox observation at10:03:04.252527, not an invented fill
        // at the1363.50 stop or16050 sampled peak. Full manager's fill was1227.45.
        f.Clock.Now = new(2026, 12, 4, 4, 33, 4, TimeSpan.Zero);
        f.Observe(option, 1288.55m, 1283.90m);
        await f.Markets.ProtectCommittedStopsAsync("bank-nifty", default);
        await f.Markets.ProtectCommittedStopsAsync("bank-nifty", default);
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var closed = await db.MarketPaperPositions.SingleAsync();
            Assert.Equal("StopLossHit", closed.Status);
            Assert.Equal(1363.50m, closed.StopLoss);
            Assert.Equal(1179m, closed.InitialStopLoss);
            Assert.Equal(60, closed.PartialExitQuantity);
            Assert.Equal(1288.55m, closed.CurrentPrice);
            Assert.Equal(0, closed.RemainingQuantity);
            Assert.Equal(1, await db.SystemEvents.CountAsync(x => x.EventType == "FastProtection.bank-nifty"));
            Assert.Equal(4489.50m - closed.CostsPaid, closed.RealisedPnl);
            Assert.True(closed.RealisedPnl > 3900);
            output.WriteLine($"Dec4 fixed-entry/partial/stop response scenario: actual net-1567.84 -> {closed.RealisedPnl:F2}; modeled difference {closed.RealisedPnl + 1567.84m:F2}; costs {closed.CostsPaid:F2}. Uses recorded1288.55LTP, not stop-price fill.");
        }
        analysed.Mark(1400, 1363.50m, f.Clock.Now);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleDb.SaveChangesAsync());
        await f.VerifyReplayAsync(option.TradingSymbol);
    }

    [DockerFact]
    public async Task SensexStopLaneDoesNotBookTargetsOrPartialsAndKeepsItsLtpConvention()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, option) = await f.AddMarketAsync("sensex");
        f.Observe(option, 130, 129); // Above target, not a guard entry/partial/target decision.
        await f.Markets.ProtectCommittedStopsAsync("sensex", default);
        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        f.Observe(option, 89, 88);
        await f.Markets.ProtectCommittedStopsAsync("sensex", default);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var closed = await db.MarketPaperPositions.SingleAsync();
        Assert.Equal(89, closed.CurrentPrice);
        Assert.Equal(90, closed.StopLoss);
        Assert.Equal(120, closed.Target);
        Assert.Equal(0, closed.PartialExitQuantity);
        Assert.Equal("StopLossHit", closed.Status);
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
        await f.VerifyReplayAsync(option.TradingSymbol);
    }

    [DockerFact]
    public async Task BankOnlyEnforcesAnAlreadyCommittedPositiveFloorNeverArmsAnEarlierRule()
    {
        await using var f = await Fixture.CreateAsync();
        var (position, option) = await f.AddMarketAsync("bank-nifty");
        f.Observe(option, 102, 101);
        await f.Markets.ProtectCommittedStopsAsync("bank-nifty", default);
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var saved = await db.MarketPaperPositions.SingleAsync(x => x.Id == position.Id);
            Assert.Null(saved.BankNiftyTrailFloorNet);
            Assert.Equal("Active", saved.Status);
            saved.RatchetBankNiftyTrailFloor(500);
            await db.SaveChangesAsync();
        }
        await f.Markets.ProtectCommittedStopsAsync("bank-nifty", default);
        await using var finalScope = f.Services.CreateAsyncScope();
        var closed = await finalScope.ServiceProvider.GetRequiredService<TradingDbContext>().MarketPaperPositions.SingleAsync();
        Assert.Equal(BankNiftyConfirmedTrail.ExitReason, closed.Status);
        Assert.Equal(101, closed.CurrentPrice);
        Assert.Equal(90, closed.StopLoss);
        Assert.Equal(500, closed.BankNiftyTrailFloorNet);
    }

    [DockerFact]
    public async Task NiftyPreservesBidExitAndSerializesConcurrentExitAttempts()
    {
        await using var f = await Fixture.CreateAsync();
        var (signal, option) = await f.AddNiftyAsync();
        f.Observe(option, 104, 102); // Existing committed stop103: only bid breaches.
        await Task.WhenAll(f.Nifty.ProtectCommittedStopsAsync(default), f.Nifty.ProtectCommittedStopsAsync(default));
        await f.Nifty.ProtectCommittedStopsAsync(default);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var closed = await db.PaperTradeResults.SingleAsync();
        Assert.Equal(102, closed.ExitPrice);
        Assert.Equal("StopLoss", closed.ExitReason);
        Assert.Equal(650, closed.Quantity);
        Assert.Equal(2, f.Journal.Records.Count(x => x.EventType == "OrderFilled"));
        Assert.Equal(1, f.Journal.Records.Count(x => x.EventType == "OrderSubmitted" && x.ClientReference == $"{signal.Id:N}-EXIT"));
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
        await f.VerifyReplayAsync(option.TradingSymbol);
    }

    [DockerFact]
    public async Task NiftyRetainsEmergencyExitPriorityWhenAStopAlsoCrosses()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, option) = await f.AddNiftyAsync();
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.ApplicationSettings.Add(new(Guid.NewGuid(), TradingMode.Paper, "EmergencyKillSwitch", "true", f.Clock.Now));
            await db.SaveChangesAsync();
        }
        f.Observe(option, 104, 102);
        await f.Nifty.ProtectCommittedStopsAsync(default);
        await using var finalScope = f.Services.CreateAsyncScope();
        var result = await finalScope.ServiceProvider.GetRequiredService<TradingDbContext>().PaperTradeResults.SingleAsync();
        Assert.Equal("EmergencyKillSwitch", result.ExitReason);
    }

    [DockerFact]
    public async Task SlowSharedReplayWriterCannotHoldUpTheCommittedNiftyStop()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddNiftyAsync();
        var option = await f.OptionAsync("NIFTY26DEC26000CE");
        f.Observe(option, 104, 102);
        var gate = (SemaphoreSlim)typeof(TradingEngineEvidenceRecorder).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Evidence)!;
        await gate.WaitAsync();
        var pending = f.Nifty.ProtectCommittedStopsAsync(default);
        try
        {
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                await using var scope = f.Services.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<TradingDbContext>().PaperTradeResults.AnyAsync()) break;
                Assert.True(DateTime.UtcNow < limit, "Nifty broker close/result incorrectly waited for replay I/O.");
                await Task.Delay(20);
            }
            Assert.False(pending.IsCompleted);
        }
        finally { gate.Release(); }
        await pending;
        Assert.Equal(2, f.Journal.Records.Count(x => x.EventType == "OrderFilled"));
    }

    [DockerFact]
    public async Task SlowSharedReplayWriterCannotHoldUpTheCommittedBankStop()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, option) = await f.AddMarketAsync("bank-nifty");
        f.Observe(option, 89, 88);
        var gate = (SemaphoreSlim)typeof(TradingEngineEvidenceRecorder).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Evidence)!;
        await gate.WaitAsync();
        var pending = f.Markets.ProtectCommittedStopsAsync("bank-nifty", default);
        try
        {
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                await using var scope = f.Services.CreateAsyncScope();
                if ((await scope.ServiceProvider.GetRequiredService<TradingDbContext>().MarketPaperPositions.SingleAsync()).Status == "StopLossHit") break;
                Assert.True(DateTime.UtcNow < limit, "Critical stop incorrectly waited for replay journal ownership.");
                await Task.Delay(20);
            }
            Assert.False(pending.IsCompleted);
        }
        finally { gate.Release(); }
        await pending;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 4, 4, 33, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Journal : IPaperBrokerJournal
    {
        public List<PaperBrokerJournalEntry> Records { get; } = [];
        public Task<IReadOnlyList<PaperBrokerJournalEntry>> ReadAllAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<PaperBrokerJournalEntry>>(Records.ToArray());
        public Task AppendAsync(PaperBrokerJournalEntry entry, CancellationToken token) { Records.Add(entry); return Task.CompletedTask; }
    }
    private sealed class Audit : IAuditWriter { public Task WriteAsync(AuditEntry entry, CancellationToken token) => Task.CompletedTask; }
    private sealed class NoNetwork : IGrowwReadOnlyGateway
    {
        public Task<GrowwQuote> GetQuoteAsync(GrowwQuoteRequest request, CancellationToken token) => throw new InvalidOperationException("Protection must use warm observations, not wait for HTTP.");
        public Task<GrowwUserProfile> GetUserProfileAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<DateOnly>> GetHistoricalExpiriesAsync(string exchange, string symbol, int year, int? month, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetHistoricalContractsAsync(string exchange, string symbol, DateOnly expiry, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwInstrumentRecord>> GetInstrumentMasterAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwPosition>> GetPositionsAsync(string segment, CancellationToken token) => throw new NotSupportedException();
        public Task<GrowwHistoricalCandles> GetHistoricalCandlesAsync(GrowwHistoricalCandleRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<GrowwOptionChain> GetOptionChainAsync(GrowwOptionChainRequest request, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class Fixture : IAsyncDisposable
    {
        public Clock Clock { get; } = new();
        public ProtectionQuoteCache Quotes { get; } = new();
        public Journal Journal { get; } = new();
        public Lots Lots { get; } = new();
        public ServiceProvider Services { get; private set; } = null!;
        public TradingEngineEvidenceRecorder Evidence { get; private set; } = null!;
        public MultiMarketPaperTradingService Markets { get; private set; } = null!;
        public AutomatedPaperTradingService Nifty { get; private set; } = null!;
        private PostgreSqlContainer? container;
        private readonly string root = Directory.CreateTempSubdirectory("fast-protection-").FullName;
        private PaperBrokerGateway broker = null!;
        private LiveExecutionWakeSignal wake = null!;
        public async Task AddFillAsync(BrokerOrderRequest request)
        {
            await broker.SubmitAsync(request,default);
            await broker.ProcessNextFillAsync(request.ClientReference,default);
        }
        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
            if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal)) throw new InvalidOperationException("Loopback test DB only.");
            if (local is null) { f.container = new PostgreSqlBuilder("postgres:18.4-alpine").Build(); await f.container.StartAsync(); local = f.container.GetConnectionString(); }
            var connection = new Npgsql.NpgsqlConnectionStringBuilder(local) { Database = "protection_" + Guid.NewGuid().ToString("N") };
            f.Services = new ServiceCollection().AddSingleton<TimeProvider>(f.Clock).AddSingleton(f.Quotes)
                .AddSingleton<ITradingLotConfigurationService>(f.Lots)
                .AddSingleton(Options.Create(new LiveNiftyOptions()))
                .AddSingleton<IAuditWriter, Audit>().AddDbContext<TradingDbContext>(x => x.UseNpgsql(connection.ConnectionString)).BuildServiceProvider();
            var scopes = f.Services.GetRequiredService<IServiceScopeFactory>();
            f.Evidence = new(scopes, f.Clock, NullLogger<TradingEngineEvidenceRecorder>.Instance, new AnalysisEvidenceSpool(f.root));
            f.wake = new();
            var options = Options.Create(new AutomatedPaperTradingOptions { Enabled = true });
            f.Markets = new(scopes, new NoNetwork(), options, Options.Create(new MarketDataOptions()), f.Clock, f.wake, f.Evidence, NullLogger<MultiMarketPaperTradingService>.Instance, f.Quotes);
            f.broker = new(new(), f.Journal, f.Clock, f.Evidence);
            f.Nifty = new(scopes, f.broker, f.broker, new(f.Clock), options, Options.Create(new MarketDataOptions()), f.Clock,
                f.Evidence, NullLogger<AutomatedPaperTradingService>.Instance, protectionQuotes: f.Quotes);
            await using var scope = f.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TradingDbContext>().Database.EnsureCreatedAsync();
            return f;
        }
        public async Task<HashSet<string>> RecordedRegularMarketsAsync()
        {
            var markets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                var row = JsonSerializer.Deserialize<AnalysisEvidenceRecord>(await File.ReadAllTextAsync(path))!;
                if (!row.EventType.StartsWith("ReplayInput.", StringComparison.Ordinal)) continue;
                var frame = JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!;
                if (frame.Engine == "regular" && frame.Series == "decision-events") markets.Add(frame.Market);
            }
            return markets;
        }
        public async Task VerifyRegularIntegrityAsync()
        {
            var frames = new List<ReplayInputFrame>();
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                var row = JsonSerializer.Deserialize<AnalysisEvidenceRecord>(await File.ReadAllTextAsync(path))!;
                if (row.EventType.StartsWith("ReplayInput.", StringComparison.Ordinal))
                    frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!);
            }
            foreach (var market in new[] { "nifty", "sensex", "bank-nifty" })
            {
                var integrity = ReplayObservedInputReader.Audit(frames.Where(x => x.Market == market).ToArray());
                Assert.True(integrity.VerifiedObservations > 0, market + " has no linked decisions.");
                Assert.Equal(0, integrity.UnsupportedObservations);
                Assert.DoesNotContain(integrity.Issues, x => !x.Contains("not sealed", StringComparison.Ordinal));
            }
        }
        public void Observe(Instrument option, decimal ltp, decimal bid)
        {
            var quote = new GrowwQuote(ltp, Clock.Now.AddMilliseconds(-500).ToUnixTimeMilliseconds(), bid, 1000, ltp + 1, 1000, null, null, null) { Source = "Upstox" };
            Quotes.Observe(new(Guid.NewGuid(), Clock.Now, new(option.Exchange, "FNO", option.TradingSymbol), quote) { Source = HistoricalQuoteObservation.UpstoxSnapshot });
        }
        public async Task<Instrument> OptionAsync(string symbol)
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TradingDbContext>().Instruments.AsNoTracking().SingleAsync(x => x.TradingSymbol == symbol);
        }
        public async Task VerifyReplayAsync(string symbol)
        {
            var frames = new List<ReplayInputFrame>();
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                var row = JsonSerializer.Deserialize<AnalysisEvidenceRecord>(await File.ReadAllTextAsync(path))!;
                if (row.EventType.StartsWith("ReplayInput.", StringComparison.Ordinal))
                    frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!);
            }
            var clocks = new List<ReplayExecutionClock>();
            var integrity = ReplayObservedInputReader.Read(frames, decision =>
            {
                if (decision.Inputs.TryGetValue("execution-clock-Exit", out var input))
                    clocks.Add(JsonSerializer.Deserialize<ReplayExecutionClock>(input.Single().Json)!);
            });
            Assert.Equal(0, integrity.UnsupportedObservations);
            Assert.True(integrity.VerifiedObservations > 0);
            Assert.Contains(clocks, x => x.AtUtc == Clock.Now && x.Symbol == symbol);
            Assert.DoesNotContain(integrity.Issues, x => x.Contains("checksum", StringComparison.Ordinal) || x.Contains("chain", StringComparison.Ordinal));
        }
        public async Task<(MarketPaperPosition, Instrument)> AddMarketAsync(string market, bool actual = false)
        {
            var exchange = market == "sensex" ? "BSE" : "NSE";
            var option = new Instrument(Guid.NewGuid(), exchange, market == "sensex" ? "SENSEX26DEC84000CE" : market == "nifty" ? "NIFTY26DEC26000CE" : "BANKNIFTY26DEC63200CE", InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, Clock.Now);
            option.UpdateBrokerMetadata("1", option.TradingSymbol, new(2026, 12, 29), 63200, 30, .05m);
            var opened = new DateTimeOffset(2026, 12, 4, 3, 55, 26, TimeSpan.Zero).AddMinutes(30);
            var position = new MarketPaperPosition(Guid.NewGuid(), market, Guid.NewGuid(), option.Id,
                market == "bank-nifty" ? BankNiftyFailedSetupCooldownPolicy.Strategy : "Index momentum breakout", Direction.Buy,
                150, actual ? 1310 : 100, actual ? 1179 : 90, actual ? 1441 : 120, opened);
            if (actual) { var peak = new DateTimeOffset(2026, 12, 4, 4, 32, 20, TimeSpan.Zero); position.Mark(1417, 1363.50m, peak); position.TakePartial(1417, 60, 245.88m, peak); }
            await using var scope = Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.Instruments.Add(option); db.MarketPaperPositions.Add(position); await db.SaveChangesAsync();
            return (position, option);
        }
        public async Task<(Signal, Instrument)> AddNiftyAsync()
        {
            var underlying = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, Clock.Now);
            var option = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26DEC26000CE", InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, Clock.Now);
            option.UpdateBrokerMetadata("2", option.TradingSymbol, new(2026, 12, 29), 26000, 65, .05m);
            var signal = new Signal(Guid.NewGuid(), Guid.NewGuid(), underlying.Id, Direction.Buy, 100, 90, 120, .8m,
                Clock.Now.AddMinutes(-10), Clock.Now.AddMinutes(-9), "nifty:v1:fixture", "{}");
            await using (var scope = Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>(); db.Instruments.AddRange(underlying, option); db.Signals.Add(signal);
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", underlying.Id, Clock.Now.AddSeconds(-5), $"LiveProtectionDesired:{signal.Id:N}", 0,
                    "{\"effectiveStop\":103,\"remainingQuantity\":650}")); await db.SaveChangesAsync();
            }
            await broker.SubmitAsync(new($"{signal.Id:N}-ENTRY", option.Id, Direction.Buy, 650, 100), default);
            await broker.ProcessNextFillAsync($"{signal.Id:N}-ENTRY", default);
            Clock.Now = Clock.Now.AddSeconds(1);
            return (signal, option);
        }
        public async ValueTask DisposeAsync()
        {
            Nifty.Dispose(); Markets.Dispose(); Evidence.Dispose(); wake.Dispose(); await Services.DisposeAsync();
            if (container is not null) await container.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
