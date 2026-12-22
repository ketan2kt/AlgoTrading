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
    public async Task WorkingStopsAndInterruptedSalesRespectBrokerAndMarketOwnership()
    {
        var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
        if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal))
            throw new InvalidOperationException("Only a loopback test database is permitted.");
        await using var container = local is null ? new PostgreSqlBuilder("postgres:18.4-alpine").Build() : null;
        if (container != null) await container.StartAsync(CancellationToken.None);
        foreach (var market in Markets)
        foreach (var route in new[] { "Groww", "Upstox" })
        {
            var connection = new NpgsqlConnectionStringBuilder(local ?? container!.GetConnectionString())
                { Database = "stops_" + Guid.NewGuid().ToString("N"), Pooling = true, MaxPoolSize = 4 };
            await VerifyLifecycleAsync(connection.ConnectionString, market, route);
        }
    }

    private static async Task VerifyLifecycleAsync(string connection, string market, string route)
    {
        var clock = new Clock();
        var now = clock.GetUtcNow();
        var broker = new ExecutionBroker(clock) { Broker = route };
        var arms = new Arms(clock) { Broker = route, Armed = false };
        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection))
            .AddSingleton<ILiveTradingArmService>(arms).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await db.Database.EnsureCreatedAsync();
        using var wake = new LiveExecutionWakeSignal();
        using var worker = new AutomaticLiveExecutionService(services.GetRequiredService<IServiceScopeFactory>(),
            broker, wake, Options.Create(new LiveExecutionOptions { BuildEnabled = true }), clock,
            NullLogger<AutomaticLiveExecutionService>.Instance);

        var nifty = market == "NIFTY";
        var exchange = nifty ? "NSE" : "BSE";
        var lot = nifty ? 65 : 20;
        var size = lot * 2;
        long sequence = 0;
        foreach (var scenario in new[] { "working", "missing", "cancelled", "rejected", "wrong-id", "wrong-ref",
            "undersized", "weak", "stronger", "timeout", "no-trigger", "closed", "during", "preflight", "unsent", "ambiguous", "lost-reply",
            "book-partial", "book-final", "wrong-book", "pending-book" })
        {
            broker.Orders.Clear();
            broker.Stops.Clear();
            broker.Positions.Clear();
            broker.Resizes.Clear();
            broker.OnBrokerLookup = null;
            broker.FailStopVerification = scenario == "timeout";
            broker.UnknownOutcome = scenario == "lost-reply";
            var key = Guid.NewGuid().ToString("N")[..10];
            var contract = new Instrument(Guid.NewGuid(), exchange, market + key + "CE",
                InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, now);
            contract.UpdateBrokerMetadata(key, contract.TradingSymbol, new(2026, 11, 30), 100, lot, .05m);
            var paper = new MarketPaperPosition(Guid.NewGuid(), market.ToLowerInvariant(), contract.Id, contract.Id,
                "normal", Direction.Buy, size, 100, 90, 120, now);
            var intent = new LiveExecutionIntent(Guid.NewGuid(), nifty ? "NIFTY" : "MARKET_POSITION", paper.Id,
                market, contract.Id, Direction.Buy, size, 100, 90, 120,
                AutomaticLiveExecutionService.LiveClientReference(paper.Id), now, route);
            db.Instruments.Add(contract);
            if (!nifty) db.MarketPaperPositions.Add(paper);
            db.LiveExecutionIntents.Add(intent);
            intent.Submitted("buy", now);
            intent.Filled(size, 100);
            intent.Protected("stop", now);
            var reference = AutomaticLiveExecutionService.ProtectionReference(intent);
            var stop = new LiveAccountOrder("stop", reference, contract.TradingSymbol, exchange, "NRML",
                Direction.Sell, size, 0, OrderState.BrokerAcknowledged, now, 90);
            var held = new LiveAccountPosition(contract.TradingSymbol, exchange, "NRML", size);
            var observed = scenario switch
            {
                "cancelled" => stop with { State = OrderState.Cancelled },
                "rejected" => stop with { State = OrderState.RejectedByBroker },
                "wrong-ref" => stop with { Reference = "manual" },
                "wrong-id" => stop with { Id = "another" },
                "weak" => stop with { Trigger = 80 },
                "stronger" => stop with { Trigger = 99 },
                "timeout" or "no-trigger" => stop with { Trigger = null },
                "undersized" or "unsent" or "ambiguous" or "book-partial" => stop with { Quantity = lot },
                "book-final" or "wrong-book" or "pending-book" => stop with { State = OrderState.Cancelled },
                _ => stop
            };
            broker.Snapshot = new(scenario == "missing" ? [] : [observed], [held], now);
            broker.Positions.Add(new(contract.Id, Direction.Buy, size, 100));
            var cancelled = false;
            BrokerOrderSnapshot? sale = null;
            broker.Lookup = r => r == reference ? new(reference, "stop", contract.Id, Direction.Sell,
                observed.Quantity, 0, null, cancelled ? OrderState.Cancelled : observed.State, now)
                : r == sale?.ClientReference ? sale : null;
            broker.CancelStop = id =>
            {
                if (id != "stop" || cancelled) throw new InvalidOperationException("Duplicate or wrong cancel.");
                cancelled = true;
            };
            broker.OnSubmit = request =>
            {
                if (request.Direction != Direction.Sell || !cancelled || request.Quantity != size)
                    throw new InvalidOperationException("Stale scale or unprotected sale.");
                sale = new(request.ClientReference, "exit", contract.Id, Direction.Sell, size, size, 100, OrderState.Filled, now);
                broker.Positions.Clear();
            };
            void Record(string action, int amount) =>
                db.PaperBrokerEvents.Add(new(Guid.NewGuid(), ++sequence, "OrderFilled", $"{paper.Id:N}-{action}",
                    $"{{\"cumulativeFilledQuantity\":{amount},\"averageFillPrice\":101}}", now));
            void Close()
            {
                if (nifty) Record("EXIT", size);
                else paper.Close(101, 1, "StopLossHit", now);
            }
            if (scenario is "closed" or "during" or "unsent" or "ambiguous" or "book-partial")
            {
                if (nifty)
                {
                    if (scenario is "closed" or "during") Record("ADDON", lot);
                    if (scenario != "during") Record("PARTIAL", lot);
                }
                else paper.TakePartial(110, lot, 1, now);
            }
            if (scenario is "unsent" or "ambiguous") intent.BeginScaleAction(
                scenario == "unsent" ? "PartialProtectionResizing" : "PartialSubmitting");
            if (scenario is "closed" or "preflight" or "lost-reply") Close();
            if (scenario is "book-partial" or "book-final" or "wrong-book" or "pending-book")
            {
                var partial = scenario == "book-partial";
                if (partial) intent.BeginScaleAction("PartialSubmitting");
                else { Close(); intent.BeginFinalExit(); intent.BeginFinalSell(); }
                var order = new LiveAccountOrder("sale", (partial ? "LQ" : "LX") + intent.SourceId.ToString("N")[..16],
                    scenario == "wrong-book" ? "OTHER" : contract.TradingSymbol, exchange, "NRML", Direction.Sell,
                    partial ? lot : size, 0, scenario == "pending-book" ? OrderState.BrokerAcknowledged : OrderState.RejectedByBroker, now);
                broker.Snapshot = new([observed, order], [held], now);
            }
            if (scenario == "during") broker.OnBrokerLookup = async () =>
            {
                broker.OnBrokerLookup = null;
                Close();
                await db.SaveChangesAsync();
            };
            if (scenario == "preflight") broker.OnBrokerLookup = () => throw new IOException("No connection before POST.");
            await db.SaveChangesAsync();
            async Task<LiveExecutionIntent> Run()
            {
                await worker.RunCycleAsync(CancellationToken.None);
                return await db.LiveExecutionIntents.AsNoTracking().SingleAsync(x => x.Id == intent.Id);
            }
            var result = await Run();
            if (scenario is "missing" or "cancelled" or "rejected" or "wrong-ref" or "wrong-id" or "stronger" or "timeout")
            {
                Assert.True(result.HasProtectionWarning, $"{market} {route} {scenario}: {result.LastError}");
                Assert.Empty(broker.Resizes);
                broker.FailStopVerification = false;
                broker.Snapshot = new([stop], [held], now);
                result = await Run();
                Assert.False(result.HasProtectionWarning);
            }
            if (scenario == "preflight")
            {
                Assert.False(cancelled);
                Assert.Empty(broker.Orders);
                Assert.Equal("FinalExitPending", result.Status);
                broker.OnBrokerLookup = null;
                result = await Run();
            }
            if (scenario == "lost-reply")
            {
                Assert.Equal("FinalSellSubmitting", result.Status);
                result = await Run();
            }
            if (scenario == "during" && result.Status != "Closed") result = await Run();
            if (scenario == "book-final")
            {
                Assert.Equal("ResidualProtected", result.Status);
                Assert.Equal(size, Assert.Single(broker.Stops).Quantity);
                Assert.Empty(broker.Orders);
                await db.LiveExecutionIntents.Where(x => x.Id == intent.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Closed"));
                db.ChangeTracker.Clear();
                continue;
            }
            if (scenario is "closed" or "preflight" or "during" or "lost-reply")
            {
                Assert.Equal("Closed", result.Status);
                var order = Assert.Single(broker.Orders);
                Assert.Equal(Direction.Sell, order.Direction);
                Assert.Equal(size, order.Quantity);
                Assert.Empty(broker.Resizes);
            }
            else
            {
                Assert.Empty(broker.Orders);
                Assert.False(cancelled);
                if (scenario is "undersized" or "weak" or "unsent" or "book-partial")
                    Assert.Equal(("stop", size, 90m), Assert.Single(broker.Resizes));
                else Assert.Empty(broker.Resizes);
                Assert.Equal(scenario switch
                {
                    "unsent" or "book-partial" => "ProtectedScaleMismatch", "ambiguous" => "PartialSubmitting",
                    "wrong-book" or "pending-book" => "FinalSellSubmitting", _ => "Protected"
                }, result.Status);
                if (scenario == "ambiguous") Assert.NotNull(result.LastError);
                await db.LiveExecutionIntents.Where(x => x.Id == intent.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Closed"));
            }
            Assert.Empty(broker.Stops);
            db.ChangeTracker.Clear();
        }
    }
}
