using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed class ShadowReportTests
{
    private static readonly string[] Markets = ["NIFTY", "SENSEX"];
    private static readonly string[] Brokers = ["Groww", "Upstox"];

    [DockerFact]
    public Task IsolatesBrokersAndPersistsEvenWhenThereIsNoLiveTrade() =>
        PostgreSqlPersistenceTests.WithDailyDatabaseAsync(async connection =>
        {
            var at = new DateTimeOffset(2026, 12, 17, 5, 10, 0, TimeSpan.Zero);
            var clock = new TestClock(at.AddMilliseconds(1100));
            await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
                .AddDbContext<TradingDbContext>(o => o.UseNpgsql(connection)).BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            await db.Database.EnsureCreatedAsync();
            var queue = new ShadowEntryQueue(NullLogger<ShadowEntryQueue>.Instance);
            using var wake = new LiveExecutionWakeSignal(queue);
            var cache = new ProtectionQuoteCache();
            using var monitor = new ShadowExecutionMonitor(queue, new TestRoutes(), cache,
                services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<ShadowExecutionMonitor>.Instance);
            foreach (var market in Markets)
            {
                var e = new ShadowEntry(Guid.NewGuid(), market, "Intraday", market + "26DEC25000CE",
                    100, 100, at, at.AddMilliseconds(50));
                wake.Observe(e);
                foreach (var broker in Brokers)
                    cache.ObserveBrokerBook(e.Contract, new GrowwQuote(100, at.ToUnixTimeMilliseconds(), 99,
                        200, broker == "Groww" ? 101 : 100, 100, 10, 50, 0) { Source = broker }, at.AddMilliseconds(400));
                await monitor.RecordAsync(await queue.Reader.ReadAsync(), default);
            }
            var reader = new EfDailyTradingDiagnosticsReader(db, clock);
            var report = await reader.ReadAsync(new(2026, 12, 17), "all", default);
            Assert.Empty(report.Trades);
            Assert.Equal(0m, report.Summary.NetRealisedPnl);
            Assert.Equal(4, report.ShadowExecution.Count);
            Assert.Equal(2, report.ShadowExecution.Count(x => x.EstimatedSlippage == 100));
            var failure = Assert.Single(report.ShadowExecution, x => x.RouteStatus == "Read failed");
            Assert.Equal("SENSEX", failure.Market);
            Assert.Null(failure.EstimatedSlippage);
            Assert.DoesNotContain("private", (await db.AuditLogs.ToListAsync()).Select(x => x.AfterJson)
                .Aggregate("", (l,r) => l + r));
            var nifty = await reader.ReadAsync(new(2026, 12, 17), "NIFTY", default);
            Assert.Equal(2, nifty.ShadowExecution.Count);
            Assert.All(nifty.ShadowExecution, row => Assert.Equal(1100, row.ReadyMs));
            Assert.Empty((await reader.ReadAsync(new(2026,12,18), "all", default)).ShadowExecution);
        });

    private sealed class TestClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    private sealed class TestRoutes : IShadowRouteProbe
    {
        public Task<ShadowRoute> ReadAsync(string broker, string market, CancellationToken token) =>
            broker == "Upstox" && market == "SENSEX" ? throw new HttpRequestException("private") :
                Task.FromResult(new ShadowRoute("OK", 150));
    }
}
