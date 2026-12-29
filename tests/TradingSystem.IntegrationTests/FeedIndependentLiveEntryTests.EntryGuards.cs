using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Risk;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FeedIndependentLiveEntryTests
{
    [DockerFact]
    public Task ColdRestartNiftyGroww() => MeasurePaperWakeAsync(false, "NIFTY", "Groww");

    [DockerFact]
    public Task ColdRestartNiftyUpstox() => MeasurePaperWakeAsync(false, "NIFTY", "Upstox");

    [DockerFact]
    public Task ColdRestartSensexGroww() => MeasurePaperWakeAsync(false, "SENSEX", "Groww");

    [DockerFact]
    public Task ColdRestartSensexUpstox() => MeasurePaperWakeAsync(false, "SENSEX", "Upstox");

    [DockerFact]
    public async Task MonitoringCycleBeforeEntryStillRequiresBothExposureChecks()
        => await MeasurePaperWakeAsync(true);

    [DockerFact]
    public Task RecheckForeignOrderDuringEmptyPositionRead() => MeasurePaperWakeAsync(false, injectForeign: true);

    private static async Task MeasurePaperWakeAsync(bool monitoring, string? onlyMarket = null, string? onlyBroker = null,
        bool injectForeign = false)
    {
        var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
        if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal))
            throw new InvalidOperationException("Only a loopback test database is permitted.");
        await using var container = local is null ? new PostgreSqlBuilder("postgres:18.4-alpine").Build() : null;
        if (container is not null) await container.StartAsync(CancellationToken.None);
        foreach (var market in onlyMarket == null ? Markets : [onlyMarket])
        foreach (var route in onlyBroker == null ? new[] { "Groww", "Upstox" } : [onlyBroker])
        {
            var conn = new NpgsqlConnectionStringBuilder(local ?? container!.GetConnectionString())
                { Database = "clock_" + Guid.NewGuid().ToString("N"), Pooling = true, MaxPoolSize = 4 };
            var clock = new Clock();
            var now = clock.GetUtcNow();
            var broker = new ExecutionBroker(clock) { Broker = route, AcknowledgeOnly = true };
            var trace = new ColdReadTrace();
            await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
                .AddDbContext<TradingDbContext>(o => o.UseNpgsql(conn.ConnectionString).AddInterceptors(trace))
                .AddSingleton<ILiveTradingArmService>(new Arms(clock) { Broker = route })
                .AddSingleton<IGrowwReadOnlyGateway>(new Data(clock))
                .AddSingleton<LiveEntryReadiness>().BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            await db.Database.EnsureCreatedAsync();
            var exchange = market == "NIFTY" ? "NSE" : "BSE";
            var lot = market == "NIFTY" ? 65 : 20;
            var size = lot * 10;
            var index = new Instrument(Guid.NewGuid(), exchange, market, InstrumentSegment.Cash, InstrumentType.Index, now);
            var option = new Instrument(Guid.NewGuid(), exchange, market + "26NOV26000PE",
                InstrumentSegment.FuturesAndOptions, InstrumentType.PutOption, now);
            option.UpdateBrokerMetadata("1", option.TradingSymbol, new(2026, 11, 30), 26000, lot, .05m);
            db.Instruments.AddRange(index, option);
            var id = Guid.NewGuid();
            if (market == "NIFTY")
            {
                db.Signals.Add(new(id, Guid.NewGuid(), index.Id, Direction.Sell, 26000, 26050, 25900, .90m, now,
                    now.AddMinutes(1), "clock:test", "{}"));
                var proposal = new { instrumentId = option.Id, proposedEntry = 100, proposedStopLoss = 90, proposedTarget = 120 };
                db.RiskDecisions.Add(new(Guid.NewGuid(), id, true, size, "[]",
                    System.Text.Json.JsonSerializer.Serialize(new { optionProposal = proposal }), now));
                db.PaperBrokerEvents.Add(new(Guid.NewGuid(), 1, "OrderFilled", $"{id:N}-ENTRY",
                    System.Text.Json.JsonSerializer.Serialize(new { cumulativeFilledQuantity = size }), now));
            }
            else db.MarketPaperPositions.Add(new(id, "sensex", index.Id, option.Id, "normal",
                Direction.Buy, size, 100, 90, 120, now));
            using var wake = new LiveExecutionWakeSignal();
            using var worker = new AutomaticLiveExecutionService(services.GetRequiredService<IServiceScopeFactory>(),
                broker, wake, Options.Create(new LiveExecutionOptions { BuildEnabled = true }), clock,
                NullLogger<AutomaticLiveExecutionService>.Instance);
            if (monitoring)
            {
                await worker.RunCycleAsync(default);
                Assert.Empty(broker.Orders);
                Assert.Empty(broker.Stops);
                Assert.Equal(1, broker.PositionChecks);
                broker.PositionChecks = 0;
            }
            await db.SaveChangesAsync();
            if (injectForeign)
            {
                broker.BeforePositionReply = async () =>
                {
                    broker.BeforePositionReply = null;
                    var source = Guid.NewGuid();
                    var conflict = new LiveExecutionIntent(Guid.NewGuid(), "MARKET_POSITION", source,
                        market, option.Id, Direction.Buy, size, 100, 90, 120,
                        AutomaticLiveExecutionService.LiveClientReference(source), now, route == "Groww" ? "Upstox" : "Groww");
                    conflict.RequireReconciliation("Unconfirmed broker execution");
                    db.LiveExecutionIntents.Add(conflict);
                    await db.SaveChangesAsync();
                };
                await worker.RunCycleAsync(default);
                Assert.Null(broker.BeforePositionReply);
                Assert.Empty(broker.Orders);
                Assert.Empty(broker.Stops);
                Assert.Equal("ReconciliationRequired", (await db.LiveExecutionIntents.AsNoTracking().SingleAsync()).Status);
                continue;
            }
            var timer = trace.Timer;
            timer.Start();
            var checksAtSend = 0;
            var commandsAtSend = 0;
            long sent = -1, observed = -1, confirmed = -1;
            broker.OnProtection = () => confirmed = timer.ElapsedMilliseconds;
            broker.OnSubmit = _ =>
            {
                commandsAtSend = trace.Commands;
                checksAtSend = broker.PositionChecks;
                sent = timer.ElapsedMilliseconds;
            };
            broker.Lookup = reference =>
            {
                if (reference != AutomaticLiveExecutionService.LiveClientReference(id)) return null;
                observed = timer.ElapsedMilliseconds;
                broker.Positions.Add(new(option.Id, Direction.Buy, size, 100));
                return new(reference, "order-1", option.Id, Direction.Buy, size, size, 100, OrderState.Filled, now);
            };
            wake.Notify();
            Assert.True(await wake.WaitAsync(TimeSpan.Zero, default, route));
            await worker.RunCycleAsync(default);
            timer.Stop();
            Assert.Equal(2, checksAtSend);
            // Guard connection checkouts across both read APIs, not host speed.
            // Wall time is measured in isolated runs.
            Assert.InRange(commandsAtSend, 1, 19);
            Assert.Equal(3, broker.PositionChecks);
            Assert.Equal(size, Assert.Single(broker.Orders).Quantity);
            Assert.Equal(size, Assert.Single(broker.Stops).Quantity);
            var intent = await db.LiveExecutionIntents.AsNoTracking().SingleAsync();
            Assert.Equal("Protected", intent.Status);
            var row = await db.MarketStrategyAudits.AsNoTracking().SingleAsync(x => x.Outcome == "LiveExecution:EntryFilledAndProtected");
            var evidence = Infrastructure.Diagnostics.DailyExecutionEvidence.Parse(row.CandleTimeUtc, row.Outcome, row.ReasonsJson);
            Assert.Equal(intent.Id, evidence?.Clock?.IntentId);
            Assert.True(sent >= 0 && observed >= sent && confirmed >= observed);
            Console.WriteLine($"CLOCK {market}/{route} idle={monitoring} send={sent} fill={observed} confirmedBy={confirmed} reconciled={timer.ElapsedMilliseconds}ms");
            Console.WriteLine($"READS {market}/{route} pre-submit={commandsAtSend}");
        }
    }

    // Count connection checkouts for both EF queries and direct ledger reads.
    private sealed class ColdReadTrace : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
    {
        internal System.Diagnostics.Stopwatch Timer { get; } = new();
        internal int Commands { get; private set; }
        internal List<long> At { get; } = [];
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> ConnectionOpeningAsync(
            System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEventData data,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Timer.IsRunning) { Commands++; At.Add(Timer.ElapsedMilliseconds); }
            return ValueTask.FromResult(result);
        }
    }

    [DockerFact]
    public async Task RestartAndLateEntryGuardsCoverBothBrokersAndBothMarkets()
    {
        var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
        if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal))
            throw new InvalidOperationException("Only a loopback test database is permitted.");
        await using var container = local is null ? new PostgreSqlBuilder("postgres:18.4-alpine").Build() : null;
        if (container is not null) await container.StartAsync(CancellationToken.None);
        foreach (var market in Markets)
        foreach (var route in new[] { "Groww", "Upstox" })
        {
            var connection = new NpgsqlConnectionStringBuilder(local ?? container!.GetConnectionString())
                { Database = "guards_" + Guid.NewGuid().ToString("N"), Pooling = true, MaxPoolSize = 4 };
            await CheckEntryGuardsAsync(connection.ConnectionString, market, route);
        }
    }

    private static async Task CheckEntryGuardsAsync(string connection, string market, string route)
    {
        var clock = new Clock();
        var now = clock.GetUtcNow();
        var broker = new ExecutionBroker(clock) { Broker = route };
        var arms = new Arms(clock) { Broker = route, Armed = false };
        var data = new Data(clock);
        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection))
            .AddSingleton<ILiveTradingArmService>(arms).AddSingleton<IGrowwReadOnlyGateway>(data)
            .AddSingleton<LiveEntryReadiness>().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await db.Database.EnsureCreatedAsync();
        using var wake = new LiveExecutionWakeSignal();
        using var worker = new AutomaticLiveExecutionService(services.GetRequiredService<IServiceScopeFactory>(),
            broker, wake, Options.Create(new LiveExecutionOptions { BuildEnabled = true }), clock,
            NullLogger<AutomaticLiveExecutionService>.Instance);
        var exchange = market == "NIFTY" ? "NSE" : "BSE";
        var lot = market == "NIFTY" ? 65 : 20;
        var size = lot * 2;
        long sequence = 0;

        void Record(Guid id, string action, int quantity) =>
            db.PaperBrokerEvents.Add(new(Guid.NewGuid(), ++sequence, "OrderFilled", $"{id:N}-{action}",
                $"{{\"cumulativeFilledQuantity\":{quantity}}}", now));

        (LiveExecutionIntent Intent, Instrument Contract, MarketPaperPosition Paper) Seed(bool events = false)
        {
            var key = Guid.NewGuid().ToString("N")[..10];
            var contract = new Instrument(Guid.NewGuid(), exchange, market + key + "CE",
                InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, now);
            contract.UpdateBrokerMetadata(key, contract.TradingSymbol, new(2026, 11, 30), 100, lot, .05m);
            var paper = new MarketPaperPosition(Guid.NewGuid(), market.ToLowerInvariant(), contract.Id, contract.Id,
                "normal", Direction.Buy, size, 100, 90, 120, now);
            if (events) Record(paper.Id, "ENTRY", size);
            else db.MarketPaperPositions.Add(paper);
            var intent = new LiveExecutionIntent(Guid.NewGuid(), events ? "NIFTY" : "MARKET_POSITION", paper.Id,
                market, contract.Id, Direction.Buy, size, 100, 90, 120,
                AutomaticLiveExecutionService.LiveClientReference(paper.Id), now, route);
            db.Instruments.Add(contract);
            db.LiveExecutionIntents.Add(intent);
            return (intent, contract, paper);
        }

        var blocker = Seed().Intent;
        blocker.RequireReconciliation("Unrelated order");
        var pending = Seed().Intent;
        var orders = new Dictionary<string, BrokerOrderSnapshot>();
        var holdings = new List<LiveAccountPosition>();
        var expected = new Dictionary<Guid, int>();
        var invalid = new List<Guid>();
        foreach (var scenario in new[] { "wrong-id", "wrong-contract", "no-holding", "full", "interrupted", "partial", "no-price" })
        {
            var (intent, contract, _) = Seed();
            var amount = scenario == "partial" ? lot : size;
            var id = "buy-" + scenario;
            if (scenario == "interrupted") intent.BeginEntrySubmission();
            else intent.Submitted(id, now);
            orders[intent.ClientReference] = new(intent.ClientReference, scenario == "wrong-id" ? "other" : id,
                scenario == "wrong-contract" ? Guid.NewGuid() : contract.Id, Direction.Buy, size, amount,
                scenario == "no-price" ? null : 100, amount == size ? OrderState.Filled : OrderState.Cancelled, now);
            if (scenario is "wrong-id" or "wrong-contract" or "no-holding")
            {
                invalid.Add(intent.Id);
                continue;
            }
            expected.Add(contract.Id, amount);
            holdings.Add(new(contract.TradingSymbol, exchange, "NRML", amount));
            broker.Positions.Add(new(contract.Id, Direction.Buy, amount, 100));
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        broker.Lookup = r => orders.GetValueOrDefault(r);
        broker.Snapshot = new([], holdings, now);
        for (var pass = 0; pass < 2; pass++)
        {
            arms.Armed = pass != 0;
            await worker.RunCycleAsync(CancellationToken.None);
            Assert.Empty(broker.Orders);
            Assert.Equal(expected.Count, broker.Stops.Count);
            foreach (var (contract, amount) in expected)
            {
                var stop = Assert.Single(broker.Stops, s => s.InstrumentId == contract);
                Assert.Equal(amount, stop.Quantity);
                Assert.Equal(90m, stop.StopLoss);
                var row = await db.LiveExecutionIntents.AsNoTracking().SingleAsync(i => i.InstrumentId == contract);
                Assert.Equal("Protected", row.Status);
                if (amount != size || row.BrokerOrderId == "buy-no-price") Assert.NotNull(row.LastError);
            }
            Assert.Equal("Pending", (await db.LiveExecutionIntents.AsNoTracking().SingleAsync(i => i.Id == pending.Id)).Status);
            Assert.Equal(invalid.Count, await db.LiveExecutionIntents.CountAsync(i =>
                invalid.Contains(i.Id) && i.Status == "ReconciliationRequired"));
        }

        // Exercise the final submission boundary directly for each quote source,
        // independently of the account-wide discovery hold tested above.
        foreach (var source in new[] { "Groww", "Upstox" })
        foreach (var scenario in new[] { "partial-before", "partial-during", "close", "trail", "stale", "future",
                     "bid-at-stop", "last-below-stop", "depth", "slow-route", "disarm", "valid", "addon",
                     "slow-broker", "partial-at-broker", "filled-no-price", "immediate-fill", "late-book", "partial-book", "probe-timeout" })
        {
            var events = market == "NIFTY";
            if (!events && scenario == "addon") continue;
            var (intent, _, paper) = Seed(events);
            var before = broker.Orders.Count;
            var stops = broker.Stops.Count;
            clock.Offset = TimeSpan.Zero;
            arms.Armed = true;
            arms.OnRead = null;
            data.Source = source;
            data.Bid = scenario == "bid-at-stop" ? 90 : 99;
            data.Last = scenario == "last-below-stop" ? 89 : 100;
            data.AgeSeconds = scenario switch { "stale" => 6, "future" => -1, _ => 0 };
            data.MissingDepth = scenario == "depth";
            void BookPartial()
            {
                if (events) Record(paper.Id, "PARTIAL", lot);
                else paper.TakePartial(110, lot, 1, now);
            }
            if (scenario == "partial-before") BookPartial();
            await db.SaveChangesAsync();
            broker.OnBrokerLookup = async () =>
            {
                if (scenario == "slow-broker") clock.Offset = TimeSpan.FromSeconds(6);
                if (scenario != "partial-at-broker") return;
                BookPartial();
                await db.SaveChangesAsync();
            };
            data.DuringQuote = async () =>
            {
                switch (scenario)
                {
                    case "partial-during": BookPartial(); break;
                    case "addon": Record(paper.Id, "ADDON", lot); break;
                    case "close":
                        if (events) Record(paper.Id, "EXIT", size);
                        else paper.Close(89, 1, "StopLossHit", now);
                        break;
                    case "trail":
                        if (events) db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", intent.InstrumentId,
                            now, NiftyProtectionHistory.Outcome(paper.Id), 0, "{\"effectiveStop\":95}"));
                        else paper.Mark(110, 95, now);
                        break;
                    case "slow-route": arms.OnRead = () => clock.Offset = TimeSpan.FromSeconds(6); break;
                    case "disarm": arms.Armed = false; break;
                }
                await db.SaveChangesAsync();
            };
            broker.DelayFillPrice = scenario == "filled-no-price";
            broker.AcknowledgeOnly = scenario is "immediate-fill" or "late-book" or "partial-book" or "probe-timeout";
            var polls = 0;
            broker.Lookup = reference =>
            {
                polls++;
                if (polls == 1 && scenario == "late-book") return null;
                if (polls == 1 && scenario == "probe-timeout") throw new TimeoutException();
                var partial = polls == 1 && scenario == "partial-book";
                return new BrokerOrderSnapshot(reference, "order-" + broker.Orders.Count, intent.InstrumentId,
                    Direction.Buy, size, partial ? lot : size, 100,
                    partial ? OrderState.PartiallyFilled : OrderState.Filled, clock.GetUtcNow());
            };
            var timer = System.Diagnostics.Stopwatch.StartNew();
            await worker.SubmitAndProtectAsync(db, intent, CancellationToken.None);
            timer.Stop();
            var valid = scenario is "valid" or "filled-no-price" || broker.AcknowledgeOnly;
            if (broker.AcknowledgeOnly)
            {
                Assert.Equal(scenario == "immediate-fill" ? 1 : 2, polls);
                Console.WriteLine($"CLOCK {market}/{route}/{source}/{scenario} submit-and-protect {timer.ElapsedMilliseconds}ms");
            }
            if (broker.DelayFillPrice) Assert.Contains("price is unavailable", intent.LastError);
            Assert.True(intent.Status == (valid ? "Protected" : "Rejected"),
                $"{market}/{route}/{source}/{scenario}: {intent.Status} {intent.LastError}");
            Assert.Equal(before + (valid ? 1 : 0), broker.Orders.Count);
            Assert.Equal(stops + (valid ? 1 : 0), broker.Stops.Count);
            if (!valid) continue;
            Assert.Equal(size, broker.Orders.Last().Quantity);
            Assert.Equal(size, broker.Stops.Last().Quantity);
            Assert.Equal(90m, broker.Stops.Last().StopLoss);
        }
    }
}
