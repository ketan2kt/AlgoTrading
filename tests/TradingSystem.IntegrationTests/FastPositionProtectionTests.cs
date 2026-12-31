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
using TradingSystem.Application.Regime;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task NiftyManagementUsesArrivingBackupBidAndWritesOneMinuteSnapshot()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource<GrowwQuote>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken pending = default;
        await using var f = await Fixture.CreateAsync((_, token) =>
        {
            calls++;
            pending = token;
            started.SetResult();
            return stalled.Task;
        });
        var (signal, option) = await f.AddNiftyAsync();
        var run = typeof(AutomatedPaperTradingService).GetMethod("RunCycleAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task Cycle() => (Task)run.Invoke(f.Nifty, [CancellationToken.None])!;
        var first = Cycle();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(6));
        f.Observe(option, 107, 104);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(pending.IsCancellationRequested);
        stalled.SetCanceled();
        await Cycle();
        Assert.Equal(1, calls);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var prefix = $"ProfitProtection:{signal.Id:N}:";
        var trace = await db.MarketStrategyAudits.SingleAsync(a => a.Outcome.StartsWith(prefix));
        using var json = JsonDocument.Parse(trace.ReasonsJson);
        Assert.Equal(104m, json.RootElement.GetProperty("currentPrice").GetDecimal());
        Assert.Empty(await db.PaperTradeResults.ToArrayAsync());
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
    }

    [DockerFact]
    public async Task BlockedSensexEntryDoesNotStopNiftyAndRecoversSafely()
        => await VerifyEntryIsolationAsync(1, "sensex");

    private static async Task VerifyEntryIsolationAsync(int blockedCall, string blocked)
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
                if (recorded.Contains("nifty"))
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
        internal int ReadCount => Volatile.Read(ref calls);
        public Func<CancellationToken, Task<TradingLotConfiguration>>? Read { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<TradingLotConfiguration> GetAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) == BlockedCall)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return Read == null ? TradingLotConfiguration.Default : await Read(token);
        }
        public Task<TradingLotConfiguration> SetAsync(int niftyLots, int sensexLots, string actor, CancellationToken token)
            => throw new NotSupportedException();
    }
    [DockerFact]
    public async Task DisplayValuationTracksCachedQuotesForBothMarketsWithoutMutatingTradingPositions()
    {
        await using var f = await Fixture.CreateAsync();
        foreach (var market in new[] { "nifty", "sensex" })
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
            Assert.Equal(90,value.RemainingUnits);
            Assert.Equal(90,value.PremiumStop);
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
    public async Task SensexStopLaneDoesNotBookTargetsOrPartialsAndKeepsItsLtpConvention()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, option) = await f.AddMarketAsync("sensex");
        f.Observe(option, 130, 129); // Above target, not a guard entry/partial/target decision.
        await f.Markets.ProtectCommittedStopsAsync("sensex", default);
        await f.AssertWakesAsync(false);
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
        await f.AssertWakesAsync(true);
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
        await f.VerifyNoReplayWritesAsync();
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
        await f.AssertWakesAsync(true);
        Assert.Equal("StopLoss", closed.ExitReason);
        Assert.Equal(650, closed.Quantity);
        Assert.Equal(2, f.Journal.Records.Count(x => x.EventType == "OrderFilled"));
        Assert.Equal(1, f.Journal.Records.Count(x => x.EventType == "OrderSubmitted" && x.ClientReference == $"{signal.Id:N}-EXIT"));
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
        await f.VerifyNoReplayWritesAsync();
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
    public async Task EvidenceMaintenanceCannotHoldUpTheCommittedNiftyStop()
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
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { gate.Release(); }
        await pending;
        Assert.Equal(2, f.Journal.Records.Count(x => x.EventType == "OrderFilled"));
    }

    [DockerFact]
    public async Task EvidenceMaintenanceCannotHoldUpTheCommittedSensexStop()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, option) = await f.AddMarketAsync("sensex");
        f.Observe(option, 89, 88);
        var gate = (SemaphoreSlim)typeof(TradingEngineEvidenceRecorder).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Evidence)!;
        await gate.WaitAsync();
        var pending = f.Markets.ProtectCommittedStopsAsync("sensex", default);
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
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { gate.Release(); }
        await pending;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 4, 4, 33, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public Action? BeforeTimer { get; set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            BeforeTimer?.Invoke();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
    private sealed class Journal : IPaperBrokerJournal
    {
        public List<PaperBrokerJournalEntry> Records { get; } = [];
        public Task<IReadOnlyList<PaperBrokerJournalEntry>> ReadAllAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<PaperBrokerJournalEntry>>(Records.ToArray());
        public Task AppendAsync(PaperBrokerJournalEntry entry, CancellationToken token) { Records.Add(entry); return Task.CompletedTask; }
    }
    private sealed class Audit : IAuditWriter { public Task WriteAsync(AuditEntry entry, CancellationToken token) => Task.CompletedTask; }
    private sealed class NoNetwork(Func<GrowwQuoteRequest, CancellationToken, Task<GrowwQuote>>? fetch = null,
        Func<GrowwHistoricalCandleRequest, CancellationToken, Task<GrowwHistoricalCandles>>? history = null,
        PaperDataSource? route = null) : IGrowwReadOnlyGateway, IPaperMarketRoute
    {
        public string GetSource(string market) => route?.GetSource(market) ?? "Groww";
        public Task<GrowwQuote> GetQuoteAsync(GrowwQuoteRequest request, CancellationToken token) =>
            fetch?.Invoke(request, token) ?? throw new InvalidOperationException("Protection must use warm observations, not wait for HTTP.");
        public Task<GrowwUserProfile> GetUserProfileAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<DateOnly>> GetHistoricalExpiriesAsync(string exchange, string symbol, int year, int? month, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetHistoricalContractsAsync(string exchange, string symbol, DateOnly expiry, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwInstrumentRecord>> GetInstrumentMasterAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwPosition>> GetPositionsAsync(string segment, CancellationToken token) => throw new NotSupportedException();
        public Task<GrowwHistoricalCandles> GetHistoricalCandlesAsync(GrowwHistoricalCandleRequest request, CancellationToken token) =>
            history?.Invoke(request, token) ?? throw new InvalidOperationException("No network in this fixture.");
        public Task<GrowwOptionChain> GetOptionChainAsync(GrowwOptionChainRequest request, CancellationToken token) => throw new NotSupportedException();
    }
    // Simulate a provider that ignores cancellation until after the next
    // serial entry wake. Only the first matching read is ever held.
    private sealed class StalledInput : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public string? Table;
        public readonly TaskCompletionSource Began = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>>
            ReaderExecutingAsync(System.Data.Common.DbCommand command,
                Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
                CancellationToken cancellationToken = default)
        {
            if (Table != null && command.CommandText.Contains(Table, StringComparison.Ordinal) && Began.TrySetResult())
            {
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return result;
        }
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
        public LiveExecutionWakeSignal Wake => wake;
        public AutomatedPaperTradingService Nifty { get; private set; } = null!;
        public FailAuditOnce Fault { get; } = new();
        public StalledInput Stall { get; } = new();
        private PostgreSqlContainer? container;
        private readonly string root = Directory.CreateTempSubdirectory("fast-protection-").FullName;
        private PaperBrokerGateway broker = null!;
        private LiveExecutionWakeSignal wake = null!;
        public async Task AddFillAsync(BrokerOrderRequest request)
        {
            await broker.SubmitAsync(request,default);
            await broker.ProcessNextFillAsync(request.ClientReference,default);
        }
        public static async Task<Fixture> CreateAsync(Func<GrowwQuoteRequest, CancellationToken, Task<GrowwQuote>>? fetch = null,
            Func<GrowwHistoricalCandleRequest, CancellationToken, Task<GrowwHistoricalCandles>>? history = null,
            ITradingStrategy? portfolio = null)
        {
            var f = new Fixture();
            var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
            if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal)) throw new InvalidOperationException("Loopback test DB only.");
            if (local is null) { f.container = new PostgreSqlBuilder("postgres:18.4-alpine").Build(); await f.container.StartAsync(); local = f.container.GetConnectionString(); }
            var connection = new Npgsql.NpgsqlConnectionStringBuilder(local) { Database = "protection_" + Guid.NewGuid().ToString("N") };
            f.Services = new ServiceCollection().AddSingleton<TimeProvider>(f.Clock).AddSingleton(f.Quotes)
                .AddSingleton<SensexContinuationFeed>().AddSingleton<PeerTurnVolumeCache>()
                .AddSingleton<PaperDataSource>().AddSingleton<NiftyDecisionFeed>().AddSingleton<StrategyRadar>()
                .AddSingleton(new MarketRegimeEngine(new MarketRegimeOptions()))
                .AddSingleton<MarketRegimeMonitor>()
                .AddScoped<IMarketRegimePersistence, EfMarketRegimePersistence>()
                .AddScoped<MarketRegimeService>()
                .AddSingleton<ITradingStrategy>(portfolio ?? IndexStrategyPortfolio.Create(new(), new()))
                .AddSingleton(Options.Create(new PriceActionStrategyOptions()))
                .AddSingleton<IGrowwReadOnlyGateway>(new NoNetwork(fetch, history))
                .AddSingleton<ITradingLotConfigurationService>(f.Lots)
                .AddSingleton(Options.Create(new LiveNiftyOptions()))
                .AddSingleton<IAuditWriter, Audit>().AddDbContext<TradingDbContext>(x =>
                    x.UseNpgsql(connection.ConnectionString).AddInterceptors(f.Fault, f.Stall)).BuildServiceProvider();
            var scopes = f.Services.GetRequiredService<IServiceScopeFactory>();
            f.Evidence = new(scopes, f.Clock, NullLogger<TradingEngineEvidenceRecorder>.Instance, new AnalysisEvidenceSpool(f.root));
            f.wake = new();
            var options = Options.Create(new AutomatedPaperTradingOptions { Enabled = true });
            f.Markets = new(scopes, new NoNetwork(history: history, route: f.Services.GetRequiredService<PaperDataSource>()),
                options, Options.Create(new MarketDataOptions()), f.Clock, f.wake, f.Evidence,
                NullLogger<MultiMarketPaperTradingService>.Instance, f.Quotes,
                f.Services.GetRequiredService<NiftyDecisionFeed>());
            f.broker = new(new(), f.Journal, f.Clock);
            f.Nifty = new(scopes, f.broker, f.broker, new(f.Clock), options, Options.Create(new MarketDataOptions()), f.Clock,
                f.Evidence, NullLogger<AutomatedPaperTradingService>.Instance, protectionQuotes: f.Quotes,
                paperDataSource: f.Services.GetRequiredService<PaperDataSource>(),
                decisionFeed: f.Services.GetRequiredService<NiftyDecisionFeed>(), liveWake: f.wake);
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
                var parts = row.EventType.Split('.');
                if (parts.Length == 3 && parts[0] == "EngineEvidence" && parts[2] == "regular") markets.Add(parts[1]);
            }
            return markets;
        }
        public async Task AssertWakesAsync(bool expected)
        {
            foreach (var brokerName in new[] { "Groww", "Upstox" })
            {
                Assert.Equal(expected, await wake.WaitAsync(TimeSpan.Zero, default, brokerName));
                Assert.False(await wake.WaitAsync(TimeSpan.Zero, default, brokerName));
            }
        }
        public async Task VerifyRegularIntegrityAsync()
        {
            var recorded = await RecordedRegularMarketsAsync();
            Assert.Equal(2, recorded.Count);
            Assert.DoesNotContain("bank-nifty", recorded);
            Assert.Contains("nifty", recorded);
            Assert.Contains("sensex", recorded);
            await VerifyNoReplayWritesAsync();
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
        public async Task VerifyNoReplayWritesAsync()
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                var row = JsonSerializer.Deserialize<AnalysisEvidenceRecord>(await File.ReadAllTextAsync(path))!;
                Assert.False(row.EventType.StartsWith("ReplayInput.", StringComparison.Ordinal));
            }
        }
        public async Task<(MarketPaperPosition, Instrument)> AddMarketAsync(string market, bool actual = false)
        {
            var exchange = market == "sensex" ? "BSE" : "NSE";
            var option = new Instrument(Guid.NewGuid(), exchange, market == "sensex" ? "SENSEX26DEC84000CE" : market == "nifty" ? "NIFTY26DEC26000CE" : throw new ArgumentOutOfRangeException(nameof(market)), InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, Clock.Now);
            option.UpdateBrokerMetadata("1", option.TradingSymbol, new(2026, 12, 29), 63200, 30, .05m);
            var opened = new DateTimeOffset(2026, 12, 4, 3, 55, 26, TimeSpan.Zero).AddMinutes(30);
            var position = new MarketPaperPosition(Guid.NewGuid(), market, Guid.NewGuid(), option.Id,
                "Index momentum breakout", Direction.Buy,
                150, actual ? 1310 : 100, actual ? 1179 : 90, actual ? 1441 : 120, opened);
            if (actual) { var peak = new DateTimeOffset(2026, 12, 4, 4, 32, 20, TimeSpan.Zero); position.Mark(1417, 1363.50m, peak); position.TakePartial(1417, 60, 245.88m, peak); }
            await using var scope = Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.Instruments.Add(option); db.MarketPaperPositions.Add(position); await db.SaveChangesAsync();
            return (position, option);
        }
        public async Task<(Signal, Instrument)> AddNiftyAsync(string strategy = "nifty",
            decimal entry = 100m, decimal stop = 90m, decimal target = 120m, decimal? prior = 103m)
        {
            var underlying = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, Clock.Now);
            var option = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26DEC26000CE", InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, Clock.Now);
            option.UpdateBrokerMetadata("2", option.TradingSymbol, new(2026, 12, 29), 26000, 65, .05m);
            var signal = new Signal(Guid.NewGuid(), Guid.NewGuid(), underlying.Id, Direction.Buy, entry, stop, target, .8m,
                Clock.Now.AddMinutes(-10), Clock.Now.AddMinutes(-9), $"{strategy}:v1:fixture", "{}");
            await using (var scope = Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>(); db.Instruments.AddRange(underlying, option); db.Signals.Add(signal);
                if (prior.HasValue)
                    db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", underlying.Id, Clock.Now.AddSeconds(-5), $"LiveProtectionDesired:{signal.Id:N}", 0,
                        JsonSerializer.Serialize(new { effectiveStop = prior.Value, remainingQuantity = 650 })));
                await db.SaveChangesAsync();
            }
            await broker.SubmitAsync(new($"{signal.Id:N}-ENTRY", option.Id, Direction.Buy, 650, entry), default);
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
