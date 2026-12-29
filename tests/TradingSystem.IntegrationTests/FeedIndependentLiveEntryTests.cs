using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Risk;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FeedIndependentLiveEntryTests
{
    private static readonly string[] Markets = ["NIFTY", "SENSEX"];
    [DockerFact]
    public Task UpstoxQuotesCanSubmitAndProtectAtGrowwForAllThreeWithoutBypassingSafety() => VerifyEntryAsync(false);

    [DockerFact]
    public Task SwingEntriesSubmitAndProtectAllThreeAndKeepFreshnessArmingAndDuplicateGuards() => VerifyEntryAsync(true);

    [DockerFact]
    public Task RestartRecoversGrowwStopsOnceForBothMarketsWhileDisarmed() => VerifyEntryAsync(false, recovery: true);

    private static async Task VerifyEntryAsync(bool swing, bool recovery = false)
    {
        var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
        if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal))
            throw new InvalidOperationException("Only a loopback test database is permitted.");
        await using var container = local is null ? new PostgreSqlBuilder("postgres:18.4-alpine").Build() : null;
        if (container is not null) await container.StartAsync(CancellationToken.None);
        var connection = new NpgsqlConnectionStringBuilder(local ?? container!.GetConnectionString());
        if (local is not null) connection.Database += recovery ? "_stop_recovery" : swing ? "_swing_execution" : "_execution";
        var clock = new Clock();
        var arms = new Arms(clock);
        var data = new Data(clock);
        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection.ConnectionString))
            .AddSingleton<ILiveTradingArmService>(arms).AddSingleton<IGrowwReadOnlyGateway>(data)
            .AddSingleton<LiveEntryReadiness>().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await db.Database.EnsureCreatedAsync();
        // The old day's fallback marker must no longer prevent live execution.
        db.ApplicationSettings.Add(new(Guid.NewGuid(), TradingMode.Paper, "PaperDataBackupSession", "\"2026-11-25\"", clock.GetUtcNow()));
        await db.SaveChangesAsync();
        var broker = new ExecutionBroker(clock);
        using var wake = new LiveExecutionWakeSignal();
        using var worker = new AutomaticLiveExecutionService(services.GetRequiredService<IServiceScopeFactory>(),
            broker, wake, Options.Create(new LiveExecutionOptions { BuildEnabled = true }), clock,
            NullLogger<AutomaticLiveExecutionService>.Instance);

        if (recovery)
        {
            await VerifyStopRecoveryAsync(db, worker, broker, arms, clock, CreateAsync);
            return;
        }

        foreach (var market in Markets)
        {
            var (intent, paper) = await CreateAsync(market);
            await worker.SubmitAndProtectAsync(db, intent, CancellationToken.None);
            Assert.Equal("Protected", intent.Status);
            Assert.Equal("Groww", intent.ExecutionBroker);
            Assert.Equal(90m, broker.Stops.Last().StopLoss);
            Assert.Equal(paper.Quantity, broker.Stops.Last().Quantity);
            Assert.Equal(paper.Quantity, broker.Orders.Last().Quantity);
            Assert.Equal("Active", paper.Status);
            Assert.Equal(90m, paper.StopLoss);
            Assert.Equal("Upstox", data.Source);
            Assert.Contains(await db.MarketStrategyAudits.Where(x => x.Outcome == "LiveExecution:EntryDataVerified")
                .Select(x => x.ReasonsJson).ToArrayAsync(), x => x.Contains("Upstox", StringComparison.Ordinal));
        }
        Assert.Equal(2, broker.Orders.Count);
        Assert.Equal(2, broker.Stops.Count);

        data.AgeSeconds = 31;
        var (stale, _) = await CreateAsync("SENSEX");
        await worker.SubmitAndProtectAsync(db, stale, CancellationToken.None);
        Assert.Equal("Rejected", stale.Status);
        Assert.Equal(2, broker.Orders.Count);
        data.AgeSeconds = 0;
        data.MissingDepth = true;
        var (depth, _) = await CreateAsync("NIFTY");
        await worker.SubmitAndProtectAsync(db, depth, CancellationToken.None);
        Assert.Equal("Rejected", depth.Status);
        Assert.Equal(2, broker.Orders.Count);
        data.MissingDepth = false;

        var (expired, _) = await CreateAsync("NIFTY", old: true);
        await worker.SubmitAndProtectAsync(db, expired, CancellationToken.None);
        Assert.Equal("Rejected", expired.Status);
        Assert.Equal(2, broker.Orders.Count);

        data.OnQuote = () => arms.Armed = false;
        var (disarmed, _) = await CreateAsync("NIFTY");
        await worker.SubmitAndProtectAsync(db, disarmed, CancellationToken.None);
        Assert.Equal("Rejected", disarmed.Status);
        Assert.Equal(2, broker.Orders.Count);
        data.OnQuote = null;
        arms.Armed = true;

        broker.UnknownOutcome = true;
        var (unknown, _) = await CreateAsync("SENSEX");
        await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(() => worker.SubmitAndProtectAsync(db, unknown, CancellationToken.None));
        Assert.Equal("ReconciliationRequired", unknown.Status);
        await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(() => worker.SubmitAndProtectAsync(db, unknown, CancellationToken.None));
        Assert.Equal(3, broker.Orders.Count); // No second submission after an uncertain broker response.
        Assert.Equal(2, broker.Stops.Count);

        async Task<(LiveExecutionIntent, MarketPaperPosition)> CreateAsync(string market, bool old = false)
        {
            var now = clock.GetUtcNow();
            var exchange = market == "SENSEX" ? "BSE" : "NSE";
            var option = new Instrument(Guid.NewGuid(), exchange, market.Replace("-", "", StringComparison.Ordinal) + Guid.NewGuid().ToString("N")[..8] + "CE",
                InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, now);
            var lot = market == "NIFTY" ? 65 : market == "SENSEX" ? 20 : 30;
            option.UpdateBrokerMetadata(Guid.NewGuid().ToString("N"), option.TradingSymbol, new(2026, 11, 30), 100, lot, .05m);
            var paper = new MarketPaperPosition(Guid.NewGuid(), (swing ? "swing-" : "") + market.ToLowerInvariant(), option.Id, option.Id,
                swing ? "Swing|BaseRecovery" : "normal", Direction.Buy, lot, 100, 90, 120, old ? now.AddMinutes(-3) : now);
            var intent = new LiveExecutionIntent(Guid.NewGuid(), "MARKET_POSITION", paper.Id, market, option.Id,
                Direction.Buy, lot, 100, 90, 120, "LE" + Guid.NewGuid().ToString("N")[..16], now, isSwing: swing);
            db.Instruments.Add(option); db.MarketPaperPositions.Add(paper); db.LiveExecutionIntents.Add(intent);
            await db.SaveChangesAsync();
            return (intent, paper);
        }
    }

    private static async Task VerifyStopRecoveryAsync(TradingDbContext db, AutomaticLiveExecutionService worker,
        ExecutionBroker broker, Arms arms, Clock clock, Func<string, bool, Task<(LiveExecutionIntent, MarketPaperPosition)>> create)
    {
        async Task<LiveExecutionIntent> Restart(Guid id)
        {
            db.ChangeTracker.Clear();
            await worker.RecoverSubmittedProtectionAsync(db, CancellationToken.None);
            db.ChangeTracker.Clear();
            return await db.LiveExecutionIntents.SingleAsync(x => x.Id == id);
        }

        foreach (var market in Markets)
        {
            var now = clock.GetUtcNow();
            var (intent, _) = await create(market, false);
            var contract = await db.Instruments.SingleAsync(i => i.Id == intent.InstrumentId);
            var reference = AutomaticLiveExecutionService.ProtectionReference(intent);
            var n = intent.Quantity;
            arms.Armed = true;
            broker.LoseStopReply = true;
            await Assert.ThrowsAsync<BrokerOrderOutcomeUnknownException>(() =>
                worker.SubmitAndProtectAsync(db, intent, CancellationToken.None));
            arms.Armed = false;
            var stops = broker.Stops.Count;
            var purchases = broker.Orders.Count;
            var entry = new LiveAccountOrder(intent.BrokerOrderId!, intent.ClientReference, contract.TradingSymbol,
                contract.Exchange, "NRML", Direction.Buy, n, n, OrderState.Filled, now);
            var held = new LiveAccountPosition(entry.Symbol, entry.Exchange, entry.Product, n);
            var buy = new BrokerOrderSnapshot(entry.Reference, entry.Id, contract.Id, Direction.Buy,
                n, n, 100, OrderState.Filled, now);
            var stop = new LiveAccountOrder("owned-stop", reference, entry.Symbol, entry.Exchange, "NRML",
                Direction.Sell, n, 0, OrderState.BrokerAcknowledged, now, 90);
            broker.Lookup = r => r == entry.Reference ? buy : null;
            broker.Snapshot = null; // account read failed, not an empty account
            Assert.Equal("ProtectionSubmitting", (await Restart(intent.Id)).Status);
            broker.Snapshot = new([entry, stop], [held], now); // reference index lags the order book
            var restored = await Restart(intent.Id);
            Assert.Equal("Protected", restored.Status);
            Assert.Equal(stop.Id, restored.ProtectionId);
            Assert.Null(restored.LastError);
            Assert.Equal(stops, broker.Stops.Count);
            Assert.Equal(purchases, broker.Orders.Count);

            // Interrupted between saving a cancelled partial buy and sending its first stop.
            var (seed, _) = await create(market, false);
            var partialContract = await db.Instruments.SingleAsync(i => i.Id == seed.InstrumentId);
            var partial = new LiveExecutionIntent(Guid.NewGuid(), "MARKET_POSITION", Guid.NewGuid(), market,
                partialContract.Id, Direction.Buy, n * 2, 100, 90, 120, "LE" + Guid.NewGuid().ToString("N")[..16], now);
            seed.Reject("Unused fixture", now);
            partial.Submitted("partial-entry", now);
            partial.Filled(n, 100);
            db.LiveExecutionIntents.Add(partial);
            await db.SaveChangesAsync();
            var first = entry with { Reference = partial.ClientReference, Id = partial.BrokerOrderId!,
                Symbol = partialContract.TradingSymbol, State = OrderState.Cancelled, Quantity = 2 * n };
            var partialRef = AutomaticLiveExecutionService.ProtectionReference(partial);
            broker.Snapshot = new([first], [held with { Symbol = first.Symbol }], now);
            broker.Lookup = r => r == first.Reference ? buy with { BrokerOrderId = first.Id, ClientReference = r,
                RequestedQuantity = 2 * n, State = OrderState.Cancelled, InstrumentId = partialContract.Id } : null;
            Assert.Equal("ProtectionRecoverySubmitting", (await Restart(partial.Id)).Status);
            Assert.Equal(stops + 1, broker.Stops.Count);
            var request = broker.Stops.Last();
            Assert.Equal(partialRef, request.ClientReference);
            Assert.Equal(n, request.Quantity);
            Assert.Equal(90m, request.StopLoss);
            Assert.Equal(first.Symbol, request.TradingSymbol);
            Assert.Equal(first.Exchange, request.Exchange);
            Assert.Equal("ProtectionRecoverySubmitting", (await Restart(partial.Id)).Status);
            broker.Snapshot = broker.Snapshot with { Orders = [first, stop with { Reference = partialRef, Symbol = first.Symbol }] };
            var found = await Restart(partial.Id);
            Assert.Equal("Protected", found.Status);
            Assert.Contains("partially filled", found.LastError);
            Assert.Equal(stops + 1, broker.Stops.Count);
            Assert.Equal(purchases, broker.Orders.Count);

            // Saved the stop reservation but died before sending. An older worker
            // holding the same row must lose its claim before it can post.
            var (missing, _) = await create(market, false);
            var option = await db.Instruments.SingleAsync(i => i.Id == missing.InstrumentId);
            missing.Submitted("filled-buy", now);
            missing.Filled(n, 100);
            missing.BeginProtection();
            await db.SaveChangesAsync();
            var original = entry with { Symbol = option.TradingSymbol, Id = missing.BrokerOrderId!, Reference = missing.ClientReference };
            broker.Snapshot = new([original], [held with { Symbol = original.Symbol }], now);
            broker.Lookup = r => r == original.Reference ? buy with { BrokerOrderId = original.Id, ClientReference = r, InstrumentId = option.Id } : null;
            broker.LoseStopReply = false;
            var repaired = await Restart(missing.Id);
            Assert.Equal("Protected", repaired.Status);
            Assert.Null(repaired.LastError);
            Assert.Equal(AutomaticLiveExecutionService.ProtectionReference(missing), broker.Stops.Last().ClientReference);
            Assert.Equal("Protected", (await Restart(missing.Id)).Status);
            Assert.Equal(stops + 2, broker.Stops.Count);
            Assert.Equal(purchases, broker.Orders.Count);
            db.ChangeTracker.Clear();
            db.Attach(missing);
            missing.ReserveInitialStopRecovery();
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 25, 4, 30, 0, TimeSpan.Zero) + Offset;
    }
    private sealed class Arms(Clock clock) : ILiveTradingArmService
    {
        public bool Armed = true;
        public string Broker { get; init; } = "Groww";
        public Action? OnRead { get; set; }
        public Task<LiveTradingArmStatus> GetAsync(CancellationToken token)
        {
            OnRead?.Invoke();
            return Task.FromResult(new LiveTradingArmStatus(true,
                Markets.Select(m => new LiveMarketArmStatus(m, Armed, clock.GetUtcNow().AddHours(-1), "test", Broker)).ToArray(),
                true, true, ["NIFTY", "SENSEX"], null, null, null, null));
        }
        public Task<LiveTradingArmStatus> SetAsync(string market, bool armed, string actor, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class Data(Clock clock) : IGrowwReadOnlyGateway
    {
        public string Source { get; set; } = "Upstox";
        public decimal Bid { get; set; } = 99m;
        public decimal Last { get; set; } = 100m;
        public decimal Ask { get; set; } = 101m;
        public Func<Task>? DuringQuote { get; set; }
        public int AgeSeconds;
        public bool MissingDepth;
        public Action? OnQuote;
        public async Task<GrowwQuote> GetQuoteAsync(GrowwQuoteRequest request, CancellationToken token)
        {
            OnQuote?.Invoke();
            if (DuringQuote is not null) await DuringQuote();
            return new GrowwQuote(Last, clock.GetUtcNow().AddSeconds(-AgeSeconds).ToUnixTimeMilliseconds(),
                Bid, MissingDepth ? 0 : 1000, Ask, 1000, 100, 10, null) { Source = Source };
        }
        public Task<GrowwUserProfile> GetUserProfileAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwPosition>> GetPositionsAsync(string segment, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<GrowwInstrumentRecord>> GetInstrumentMasterAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<GrowwOptionChain> GetOptionChainAsync(GrowwOptionChainRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<GrowwHistoricalCandles> GetHistoricalCandlesAsync(GrowwHistoricalCandleRequest request, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<DateOnly>> GetHistoricalExpiriesAsync(string exchange, string underlyingSymbol, int year, int? month, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetHistoricalContractsAsync(string exchange, string underlyingSymbol, DateOnly expiryDate, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class ExecutionBroker(Clock clock) : ILiveExecutionBrokerGateway
    {
        public string Broker { get; init; } = "Groww";
        public string Account => "primary";
        public TradingMode Mode => TradingMode.Live;
        public bool UnknownOutcome;
        public bool LoseStopReply;
        public bool DelayFillPrice;
        public bool AcknowledgeOnly;
        public List<(string Id, int Quantity, decimal Trigger)> Resizes { get; } = [];
        public bool FailStopVerification;
        public LiveAccountSnapshot? Snapshot;
        public Func<string, BrokerOrderSnapshot?>? Lookup;
        public List<BrokerPositionSnapshot> Positions { get; } = [];
        public Action<string>? CancelStop;
        public Action<BrokerOrderRequest>? OnSubmit;
        public Action? OnProtection;
        public List<BrokerOrderRequest> Orders { get; } = [];
        public List<BrokerProtectionRequest> Stops { get; } = [];
        public decimal ProtectionLimit(decimal stopLoss) => stopLoss - 1;
        public Func<Task>? OnBrokerLookup { get; set; }
        public async Task<BrokerOrderSnapshot> SubmitEntryAsync(BrokerOrderRequest request,
            Func<CancellationToken, Task> beforeSend, CancellationToken cancellationToken)
        {
            if (OnBrokerLookup is not null) await OnBrokerLookup();
            await beforeSend(cancellationToken);
            return await SubmitAsync(request, cancellationToken);
        }
        public Task<BrokerOrderSnapshot> SubmitAsync(BrokerOrderRequest request, CancellationToken token)
        {
            Orders.Add(request);
            OnSubmit?.Invoke(request);
            if (UnknownOutcome) throw new BrokerOrderOutcomeUnknownException(request.ClientReference);
            if (AcknowledgeOnly && request.Direction == Direction.Buy)
                return Task.FromResult(new BrokerOrderSnapshot(request.ClientReference, "order-" + Orders.Count, request.InstrumentId,
                    request.Direction, request.Quantity, 0, null, OrderState.BrokerAcknowledged, clock.GetUtcNow()));
            return Task.FromResult(new BrokerOrderSnapshot(request.ClientReference, "order-" + Orders.Count, request.InstrumentId,
                request.Direction, request.Quantity, request.Quantity, DelayFillPrice ? null : 100, OrderState.Filled, clock.GetUtcNow()));
        }
        public Task<BrokerProtectionSnapshot> CreateProtectionAsync(BrokerProtectionRequest request, CancellationToken token)
        {
            Stops.Add(request);
            OnProtection?.Invoke();
            if (LoseStopReply) throw new BrokerOrderOutcomeUnknownException(request.ClientReference);
            return Task.FromResult(new BrokerProtectionSnapshot(request.ClientReference, "stop-" + Stops.Count, "TRIGGER_PENDING", request.Quantity, request.StopLoss, clock.GetUtcNow()));
        }
        public int PositionChecks;
        public Func<Task>? BeforePositionReply { get; set; }
        public async Task<IReadOnlyList<BrokerPositionSnapshot>> GetPositionsAsync(CancellationToken token)
        {
            PositionChecks++;
            if (BeforePositionReply != null) await BeforePositionReply();
            return Positions;
        }
        public Task<BrokerOrderSnapshot?> GetOrderAsync(string reference, CancellationToken token) => Task.FromResult(Lookup?.Invoke(reference));
        public Task<BrokerOrderSnapshot> CancelAsync(string reference, CancellationToken token) => throw new NotSupportedException();
        public Task<BrokerReconciliationResult> ReconcileAsync(IReadOnlyCollection<ExpectedBrokerPosition> expectedPositions, CancellationToken token) => throw new NotSupportedException();
        public Task CancelProtectionAsync(string id, CancellationToken token)
        {
            (CancelStop ?? throw new NotSupportedException())(id);
            return Task.CompletedTask;
        }
        public Task<BrokerProtectionSnapshot> ModifyProtectionAsync(string id, int quantity, decimal stopLoss, CancellationToken token)
        {
            Resizes.Add((id, quantity, stopLoss));
            return ConfirmProtectionAsync(id, quantity, stopLoss, token);
        }
        public Task<BrokerProtectionSnapshot> ConfirmProtectionAsync(string id, int quantity, decimal stopLoss, CancellationToken token) =>
            FailStopVerification ? throw new IOException("Broker confirmation missing") :
            Task.FromResult(new BrokerProtectionSnapshot("", id, "TRIGGER_PENDING", quantity, stopLoss, clock.GetUtcNow()));
        public Task<LiveAccountSnapshot> ReadAccountAsync(CancellationToken token) =>
            Task.FromResult(Snapshot ?? throw new IOException("Snapshot unavailable."));
        public Task<ExternalExitFill> ReadExternalFillAsync(string id, int expectedQuantity, CancellationToken token) => throw new NotSupportedException();
    }
}
