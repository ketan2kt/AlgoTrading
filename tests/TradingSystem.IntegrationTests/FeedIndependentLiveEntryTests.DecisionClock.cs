using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Auditing;
using TradingSystem.Domain;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Risk;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Auditing;
using TradingSystem.Infrastructure.Broker;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FeedIndependentLiveEntryTests
{
    private sealed class FixtureAuthorization : IUpstoxExecutionAuthorization
    {
        public string AuthorizationUrl(string state) => throw new NotSupportedException();
        public Task CompleteAsync(string code, string actor, CancellationToken token) => throw new NotSupportedException();
        public Task<UpstoxExecutionReadiness> GetStatusAsync(CancellationToken token) =>
            Task.FromResult(new UpstoxExecutionReadiness(true, true, true, false, null, ["NFO", "BFO"], "fixture"));
    }

    [Fact]
    public async Task UnavailableEntryWarmupCannotBlockTheWorker()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var warmup = new EntryReadWarmup(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<EntryReadWarmup>.Instance);
        await warmup.StartAsync(default);
        await warmup.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [DockerFact]
    public Task FirstWriteAndRestartKeepJournalBoundaries() =>
        PostgreSqlPersistenceTests.WithDailyDatabaseAsync(async connection =>
        {
            var clock = new Clock();
            await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
                .AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection, p => p.EnableRetryOnFailure(3)))
                .BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            await db.Database.EnsureCreatedAsync();
            var journal = new EfPaperBrokerJournal(services.GetRequiredService<IServiceScopeFactory>());
            var order = new BrokerOrderRequest("test-ENTRY", Guid.NewGuid(), Direction.Buy, 650, 100);
            var first = new PaperBrokerGateway(new(), journal, clock);
            await first.SubmitAsync(order, default);
            await first.ProcessNextFillAsync(order.ClientReference, default);
            var original = await journal.ReadAllAsync(default);
            Assert.Equal(2, original.Count);
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                journal.AppendAsync(original[1] with { Id = Guid.NewGuid() }, default));
            var after = new PaperBrokerGateway(new(), journal, clock);
            var recovered = await after.SubmitAsync(order, default);
            Assert.Equal(OrderState.Filled, recovered.State);
            Assert.Equal(order.Quantity, recovered.FilledQuantity);
            Assert.Equal(original.ToArray(), (await journal.ReadAllAsync(default)).ToArray());
        });

    // Keep the exchange clock deterministic, but measure real elapsed time
    // including both PostgreSQL commits. Neither broker nor price leaves loopback.
    internal static async Task MeasureDecisionAsync(TradingDbContext db, DateTimeOffset now, string market,
        string route, LiveExecutionWakeSignal wake, decimal price, Func<Task> decide)
    {
        var clock = new Clock();
        clock.Offset = now - clock.GetUtcNow();
        var broker = new ExecutionBroker(clock) { Broker = route, AcknowledgeOnly = true };
        var data = new Data(clock) { Last = price, Ask = price, Bid = price - .05m };
        var connection = db.Database.GetConnectionString()!;
        var options = Options.Create(new LiveExecutionOptions { BuildEnabled = true });
        var trace = new ColdReadTrace();
        // Only this isolated test database; exercise the real persisted route reader.
        foreach (var name in Markets)
            db.ApplicationSettings.Add(new ApplicationSetting(Guid.NewGuid(), TradingMode.Live,
                EfLiveTradingArmService.KeyPrefix + name, System.Text.Json.JsonSerializer.Serialize(new
                { Armed = true, ChangedAtUtc = now.AddHours(-1), ChangedBy = "fixture", ExecutionBroker = route }), now));
        await db.SaveChangesAsync();
        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection).AddInterceptors(trace))
            .AddSingleton(wake).AddSingleton(options)
            .AddScoped<IAuditWriter, EfAuditWriter>()
            .AddSingleton<IUpstoxExecutionAuthorization>(new FixtureAuthorization())
            .AddScoped<ILiveTradingArmService, EfLiveTradingArmService>()
            .AddSingleton<IGrowwReadOnlyGateway>(data)
            .AddSingleton<LiveEntryReadiness>().BuildServiceProvider();
        using var worker = new AutomaticLiveExecutionService(services.GetRequiredService<IServiceScopeFactory>(),
            broker, wake, Options.Create(new LiveExecutionOptions { BuildEnabled = true }), clock,
            NullLogger<AutomaticLiveExecutionService>.Instance);
        // No hosted warmup, preflight query or idle order cycle before decision.
        Assert.Empty(broker.Orders);
        Assert.Empty(broker.Stops);
        var timer = trace.Timer;
        long firstPositions = -1, quote = -1;
        broker.BeforePositionReply = () =>
        {
            if (firstPositions < 0) firstPositions = timer.ElapsedMilliseconds;
            return Task.CompletedTask;
        };
        data.OnQuote = () => quote = timer.ElapsedMilliseconds;
        long sent = -1, observed = -1, confirmed = -1;
        broker.OnSubmit = _ => sent = timer.ElapsedMilliseconds;
        // Starting the protective order is an upper bound: the live worker
        // has already received and checked the complete fill at this point.
        broker.OnProtection = () => confirmed = timer.ElapsedMilliseconds;
        broker.Lookup = reference =>
        {
            var order = Assert.Single(broker.Orders);
            Assert.Equal(order.ClientReference, reference);
            observed = timer.ElapsedMilliseconds;
            broker.Positions.Add(new(order.InstrumentId, Direction.Buy, order.Quantity, price));
            return new(reference, "order-1", order.InstrumentId, Direction.Buy, order.Quantity,
                order.Quantity, price, OrderState.Filled, now);
        };
        Assert.False(await wake.WaitAsync(TimeSpan.Zero, default, route));
        using var load = new EntryCpuLoad();
        timer.Start();
        var commit = decide();
        var woke = wake.WaitAsync(TimeSpan.FromSeconds(10), default, route);
        if (await Task.WhenAny(woke,commit) == commit) await commit;
        Assert.True(await woke);
        var paper = timer.ElapsedMilliseconds;
        await worker.RunCycleAsync(default);
        await commit;
        load.Stop();
        timer.Stop();
        Console.WriteLine("CLOCK execution DB opens " + string.Join(",", trace.At.Where(t => t <= sent)));
        Assert.True(confirmed >= observed && observed >= sent && sent >= paper);
        Assert.Equal(market == "NIFTY" ? 650 : 200, Assert.Single(broker.Orders).Quantity);
        Assert.Equal(broker.Orders[0].Quantity, Assert.Single(broker.Stops).Quantity);
        Assert.Equal("Protected", (await db.LiveExecutionIntents.AsNoTracking().SingleAsync()).Status);
        Console.WriteLine($"CLOCK {market}/{route} decision-to-paper={paper} exposure={firstPositions} quote={quote} send={sent} received={observed} confirmedBy={confirmed}ms");
        if (load.Enabled) Assert.InRange(confirmed, 1, 1999);
        // A light routing read may omit dashboard history, never a change
        // to selection, readiness, or a disarm committed by another scope.
        using var routes = services.CreateScope();
        var arm = routes.ServiceProvider.GetRequiredService<ILiveTradingArmService>();
        var dashboard = await arm.GetAsync(default);
        Assert.Equal("Protected", dashboard.LatestIntentStatus);
        Assert.Equal(dashboard.Markets.ToArray(), (await arm.GetRoutingAsync(default)).Markets.ToArray());
        var setting = await db.ApplicationSettings.SingleAsync(x =>
            x.Key == EfLiveTradingArmService.KeyPrefix + market && x.Mode == TradingMode.Live);
        setting.ChangeValue("{}", now.AddSeconds(1));
        await db.SaveChangesAsync();
        Assert.False((await arm.GetRoutingAsync(default)).ForMarket(market)!.Armed);
    }

    [DockerFact]
    public Task NiftyDecisionClockIncludesAdmissionJournalPaperAndBrokerFill() => CheckNiftyDecisionAsync("Groww");

    [DockerFact]
    public Task NiftyUpstoxDecisionClockIncludesAdmissionJournalPaperAndBrokerFill() => CheckNiftyDecisionAsync("Upstox");

    private static async Task CheckNiftyDecisionAsync(string route)
    {
        await PostgreSqlPersistenceTests.WithDailyDatabaseAsync(async connection =>
            {
                var clock = new Clock();
                clock.Offset = TimeSpan.FromMinutes(20); // 10:20 IST, 65 completed bars from the open
                var now = clock.GetUtcNow();
                var start = now.AddMinutes(-65);
                var paperTrace = new ColdReadTrace();
                await using var services = new ServiceCollection()
                    .AddSingleton<TimeProvider>(clock)
                    .AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection).AddInterceptors(paperTrace)).BuildServiceProvider();
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                await db.Database.EnsureCreatedAsync();
                var idx = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, now);
                var opt = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26NOV25250PE",
                    InstrumentSegment.FuturesAndOptions, InstrumentType.PutOption, now);
                var expiry = new DateOnly(2026,11,30);
                opt.UpdateBrokerMetadata("101", opt.TradingSymbol, expiry, 25250, 65, .05m);
                db.Instruments.AddRange(idx, opt);
                await db.SaveChangesAsync();
                var scopes = services.GetRequiredService<IServiceScopeFactory>();
                var broker = new PaperBrokerGateway(new(), new EfPaperBrokerJournal(scopes), clock);
                var audit = new EfPaperLifecycleAuditStore(db, new EfAuditWriter(db), clock);
                using var wake = new LiveExecutionWakeSignal();
                // Same rejection structure as NiftyFailedReboundTests. The policy
                // must generate the signal; no approved decision or filled row is seeded.
                var bars = Enumerable.Range(0, 65).Select(i =>
                {
                    var price = i < 20 ? 25400m : i < 35 ? 25320m : 25200m;
                    return new StrategyPriceBar(start.AddMinutes(i), price, price + 4, price - 4, price);
                }).ToArray();
                for (var i = 0; i < 14; i++)
                {
                    var close = 25180m + 6 * i;
                    bars[50 + i] = new(start.AddMinutes(50 + i), close - 5, close + 2, close - 7, close);
                }
                bars[61] = new(start.AddMinutes(61), 25244, 25252, 25242, 25250);
                bars[62] = new(start.AddMinutes(62), 25250, 25256, 25241, 25254);
                bars[63] = new(start.AddMinutes(63), 25256, 25260, 25252, 25259);
                bars[64] = new(start.AddMinutes(64), 25260, 25261, 25254, 25255);
                var context = new StrategyEvaluationContext(idx.Id, now, bars[^1].Close, 25404, 25396, 1m,
                    MarketRegime.GapUpRejection, Direction.Sell, .75m, true, true, null, 0)
                {
                    Vwap = 25310m, FastEma = 25240m, SlowEma = 25230m, AtrPercent = .04m,
                    RecentCandles = bars.TakeLast(30).ToArray()
                };
                var stages = paperTrace.Timer;
                await MeasureDecisionAsync(db, now, "NIFTY", route, wake, 100, async () =>
                {
                    stages.Start();
                    var signal = Assert.IsType<StrategySignal>(NiftyFailedReboundPolicy.Find(context, bars));
                    var policy = stages.ElapsedMilliseconds;
                    var book = new GrowwQuote(100, now.ToUnixTimeMilliseconds(), 99.95m, 1000, 100, 1000,
                        10000, 50000, null);
                    await audit.PersistSignalAsync(signal, default);
                    var recorded = stages.ElapsedMilliseconds;
                    var admission = NiftyOptionAdmissionPolicy.Evaluate(new(book, false, 1.5m, 500, 100, 100,
                        DateOnly.FromDateTime(now.UtcDateTime), expiry, 10, 1, .05m, 65, 10,
                        new("nifty", ProfessionalTradeRegime.Directional, signal.Confidence, 1.1m,
                            2, null, null, null, 0, null, null, 0, false, 0, true),
                        new(0, 0, 65, 10, 100000, 1000000, 0, 0, 0, 100000, 0, 8, false, true, true)));
                    Assert.True(admission.Approved);
                    var risk = admission.RiskDecision!;
                    var admitted = stages.ElapsedMilliseconds;
                    await audit.PersistRiskDecisionAsync(signal.SignalId, risk, default, new PaperOptionExecutionProposal(
                        opt.Id, opt.TradingSymbol, "PutOption", expiry, 25250, 65, 10, admission.Pricing.EntryPrice,
                        admission.StopLoss, admission.Target));
                    var riskWritten = stages.ElapsedMilliseconds;
                    Assert.False(await EfPaperKillSwitchService.ActiveAsync(db, default));
                    Assert.True(NiftyFinalEntryTimingPolicy.Evaluate(now, now, 60, [], signal.Direction).Permitted);
                    var cleared = stages.ElapsedMilliseconds;
                    await AutomatedPaperTradingService.CommitApprovedEntryAsync(broker, broker, wake,
                        signal.SignalId, opt.Id, risk.ApprovedQuantity, admission.Pricing.EntryPrice, default);
                    stages.Stop();
                    Console.WriteLine($"CLOCK NIFTY policy={policy} recorded={recorded} admitted={admitted} risk={riskWritten} cleared={cleared} committed={stages.ElapsedMilliseconds} DB opens={string.Join(",", paperTrace.At)}");
                });
            });
    }
}
