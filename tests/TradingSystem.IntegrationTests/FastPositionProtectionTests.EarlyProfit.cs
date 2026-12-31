using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task BothNiftyCutoffStrategiesCommitBidProtectionBeforeReturningToTheCutoffLoop()
    {
        foreach (var strategy in new[] { NiftyForecastPolicy.Interest, NiftyForecastPolicy.Forecast })
        {
            await using var f = await Fixture.CreateAsync();
            var (signal, option) = await f.AddNiftyAsync(strategy, 189.15m, 170.20m, 208.10m, null);
            var cycle = typeof(AutomatedPaperTradingService).GetMethod("RunCycleAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            f.Observe(option, 202m, 200.55m);
            await (Task)cycle.Invoke(f.Nifty, [CancellationToken.None])!;
            await using var scope = f.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var desired = await db.MarketStrategyAudits.SingleAsync(a =>
                a.Outcome == $"LiveProtectionDesired:{signal.Id:N}");
            using var doc = JsonDocument.Parse(desired.ReasonsJson);
            Assert.Equal(197.10m, doc.RootElement.GetProperty("effectiveStop").GetDecimal());
            Assert.Empty(await db.PaperTradeResults.ToArrayAsync());
            f.Clock.Now = f.Clock.Now.AddSeconds(1);
            f.Observe(option, 201m, 197m);
            await f.Nifty.ProtectCommittedStopsAsync(default);
            var result = await db.PaperTradeResults.SingleAsync();
            Assert.Equal(197m, result.ExitPrice);
            Assert.Equal(650, result.Quantity);
            Assert.Equal("StopLoss", result.ExitReason);
            Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
        }
    }

    [DockerFact]
    public async Task SensexRangeLockIsSavedAndReadableByTheIndependentStopWorker()
    {
        await using var f = await Fixture.CreateAsync();
        var (original, option) = await f.AddMarketAsync("sensex");
        var position = new MarketPaperPosition(Guid.NewGuid(), "sensex", original.UnderlyingInstrumentId,
            option.Id, "intraday-range-breakout-retest", Direction.Buy,
            250, 796.10m, 716.50m, 875.70m, original.OpenedAtUtc);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        db.MarketPaperPositions.Remove(original);
        await db.SaveChangesAsync();
        db.MarketPaperPositions.Add(position);
        await db.SaveChangesAsync();
        f.Observe(option, 819.85m, 818m);
        var manage = typeof(MultiMarketPaperTradingService).GetMethod("ManagePositionsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)manage.Invoke(f.Markets, [db, TradingMarketCatalog.Sensex, position.Id, false, CancellationToken.None])!;
        await db.Entry(position).ReloadAsync();
        Assert.Equal(807.95m, position.StopLoss);
        Assert.Equal("Active", position.Status);
        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        f.Observe(option, 807.50m, 807.20m);
        await f.Markets.ProtectCommittedStopsAsync("sensex", default);
        await db.Entry(position).ReloadAsync();
        Assert.Equal("StopLossHit", position.Status);
        Assert.Equal(807.50m, position.CurrentPrice);
        Assert.True(position.RealisedPnl > 0);
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
    }
}
