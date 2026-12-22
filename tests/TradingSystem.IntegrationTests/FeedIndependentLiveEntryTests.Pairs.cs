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
    public async Task HeroZeroRecoversBothLegsWithoutDuplicatingSales()
    {
        var local = Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION");
        if (local is not null && !local.StartsWith("Host=127.0.0.1;", StringComparison.Ordinal))
            throw new InvalidOperationException("Only a loopback test database is permitted.");
        await using var container = local is null ? new PostgreSqlBuilder("postgres:18.4-alpine").Build() : null;
        if (container is not null) await container.StartAsync(CancellationToken.None);
        foreach (var market in Markets)
        foreach (var scenario in new[] { "rejected", "submitted", "partial", "lostReply", "normal", "held", "warning" })
        {
            var connection = new NpgsqlConnectionStringBuilder(local ?? container!.GetConnectionString())
                { Database = "pair_" + Guid.NewGuid().ToString("N"), Pooling = false };
            await VerifyPairAsync(connection.ConnectionString, market, scenario);
        }
    }

    private static async Task VerifyPairAsync(string connection, string market, string scenario)
    {
        var clock = new Clock();
        var now = clock.GetUtcNow();
        var broker = new ExecutionBroker(clock);
        var arms = new Arms(clock) { Armed = false };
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

        var exchange = market == "NIFTY" ? "NSE" : "BSE";
        var lot = market == "NIFTY" ? 65 : 20;
        var underlying = Guid.NewGuid();
        var orders = new Dictionary<string, BrokerOrderSnapshot>();
        var symbols = new Dictionary<Guid, string>();
        foreach (var side in new[] { "CE", "PE" })
        {
            var contract = new Instrument(Guid.NewGuid(), exchange, market + side, InstrumentSegment.FuturesAndOptions,
                side == "CE" ? InstrumentType.CallOption : InstrumentType.PutOption, now);
            contract.UpdateBrokerMetadata(side, contract.TradingSymbol, new(2026, 11, 25), 100, lot, .05m);
            db.Instruments.Add(contract);
            symbols.Add(contract.Id, contract.TradingSymbol);
            var paper = new MarketPaperPosition(Guid.NewGuid(), market.ToLowerInvariant(), underlying, contract.Id,
                $"Hero Zero|pair|{side}", Direction.Buy, 2 * lot, 100, 20, 500, now);
            db.MarketPaperPositions.Add(paper);
            var intent = new LiveExecutionIntent(Guid.NewGuid(), "MARKET_POSITION", paper.Id, market, contract.Id,
                Direction.Buy, paper.Quantity, 100, 20, 500, AutomaticLiveExecutionService.LiveClientReference(paper.Id), now);
            db.LiveExecutionIntents.Add(intent);
            intent.Submitted("buy" + side, now);
            if (side == "PE" && scenario is "submitted" or "rejected")
            {
                if (scenario == "rejected") intent.Reject("declined", now);
                else orders[intent.ClientReference] = new(intent.ClientReference, "buyPE", contract.Id,
                    Direction.Buy, 2 * lot, 0, null, OrderState.RejectedByBroker, now);
                continue;
            }
            var filled = side == "PE" && scenario is not ("normal" or "warning") ? lot : 2 * lot;
            intent.Filled(filled, 100);
            intent.BeginProtection();
            intent.Protected("stop" + side, now);
            if (scenario == "held" && side == "PE") intent.BeginExternalReconciliation();
            if (scenario == "warning" && side == "CE") intent.RecordExitUncertainty("Diagnostic only");
            broker.Positions.Add(new(contract.Id, Direction.Buy, filled, 100));
            var reference = AutomaticLiveExecutionService.ProtectionReference(intent);
            orders[reference] = new(reference, "stop" + side, contract.Id, Direction.Sell, filled, 0,
                null, OrderState.BrokerAcknowledged, now);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        broker.Lookup = r => orders.GetValueOrDefault(r);
        broker.CancelStop = id =>
        {
            var stop = orders.Values.Single(o => o.BrokerOrderId == id);
            orders[stop.ClientReference] = stop with { State = OrderState.Cancelled };
        };
        broker.OnSubmit = order =>
        {
            var position = broker.Positions.Single(p => p.InstrumentId == order.InstrumentId);
            if (order.Direction != Direction.Sell || order.Quantity != position.Quantity)
                throw new InvalidOperationException("Unexpected quantity or entry.");
            broker.Positions.Remove(position);
            orders.Add(order.ClientReference, new(order.ClientReference, "exit" + broker.Orders.Count,
                order.InstrumentId, Direction.Sell, order.Quantity, order.Quantity, 100, OrderState.Filled, now));
            broker.UnknownOutcome = scenario == "lostReply" && broker.Orders.Count == 1;
        };

        for (var pass = 0; pass < 3; pass++)
        {
            broker.Snapshot = new(orders.Values.Where(o => o.ClientReference.StartsWith("LP", StringComparison.Ordinal) &&
                !(scenario == "held" && o.BrokerOrderId == "stopPE")).Select(o =>
                new LiveAccountOrder(o.BrokerOrderId, o.ClientReference, symbols[o.InstrumentId], exchange, "NRML",
                    Direction.Sell, o.RequestedQuantity, o.FilledQuantity, o.State, now, 20)).ToArray(), broker.Positions.Select(p =>
                new LiveAccountPosition(symbols[p.InstrumentId], exchange, "NRML", p.Quantity)).ToArray(), now);
            await worker.RunCycleAsync(CancellationToken.None);
        }

        Assert.All(await db.MarketPaperPositions.AsNoTracking().ToListAsync(), p => Assert.Equal("Active", p.Status));
        if (scenario is "normal" or "held" or "warning")
        {
            Assert.Empty(broker.Orders);
            Assert.Equal(2, broker.Positions.Count);
            Assert.All(orders.Values, o => Assert.Equal(OrderState.BrokerAcknowledged, o.State));
            return;
        }
        Assert.Empty(broker.Positions);
        Assert.Equal(scenario is "submitted" or "rejected" ? 1 : 2, broker.Orders.Count);
        Assert.All(broker.Orders, order => Assert.Equal(Direction.Sell, order.Direction));
        Assert.Equal(broker.Orders.Count, broker.Orders.Select(o => o.InstrumentId).Distinct().Count());
        Assert.All(await db.LiveExecutionIntents.AsNoTracking().ToListAsync(), i =>
            Assert.True(i.Status is "Closed" or "Rejected", $"{market} {scenario}: {i.Status}, {i.LastError}"));
    }
}
