using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed class ReplayObservedInputPersistenceTests
{
    [DockerFact]
    public async Task KeysetPagesDoNotLoseEqualTimestampRowsAcrossAllThreeMarkets()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        var options = new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(container.GetConnectionString()).Options;
        await using var db = new TradingDbContext(options, TimeProvider.System);
        await db.Database.EnsureCreatedAsync();
        var at = new DateTimeOffset(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
        foreach (var market in new[] { "nifty", "sensex", "bank-nifty" })
        {
            var tape = new ReplayInputTape();
            for (var i = 0; i < 2105; i++)
            {
                var frame = tape.Prepare(market, "regular", "spot-session", "Groww", at,
                    [new("price", i.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
                tape.Apply(frame);
                db.SystemEvents.Add(new SystemEvent(Guid.NewGuid(), "Information", $"ReplayInput.{market}.regular",
                    "Page boundary fixture", at, JsonSerializer.Serialize(frame)));
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new EfReplayObservedInputStore(db, TimeProvider.System);
        foreach (var market in new[] { "nifty", "sensex", "bank-nifty" })
        {
            var frames = await store.ReadAsync(new(2026, 12, 3), market, default);
            Assert.Equal(2105, frames.Count);
            Assert.All(frames, x => Assert.Equal(market, x.Market));
            Assert.Equal(Enumerable.Range(1, 2105).Select(x => (long)x), frames.Select(x => x.Sequence).Order());
            var integrity = ReplayObservedInputReader.Read(frames, _ => Assert.Fail("No decisions in paging fixture."));
            Assert.DoesNotContain(integrity.Issues, x => x.Contains("chain", StringComparison.Ordinal));
        }
        Assert.Equal(6315, await db.SystemEvents.CountAsync());
    }

    [DockerFact]
    public async Task JournalReadsAreDatedMarketSpecificAndDoNotMutateStoredEvidence()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        var options = new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(container.GetConnectionString()).Options;
        await using var db = new TradingDbContext(options, TimeProvider.System);
        await db.Database.EnsureCreatedAsync();
        var at = new DateTimeOffset(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
        var frame = new ReplayInputTape().Prepare("nifty", "regular", "spot-session", "Groww", at,
            [new("candle", "{\"close\":100}")]);
        db.SystemEvents.Add(new SystemEvent(Guid.NewGuid(), "Information", "ReplayInput.nifty.regular",
            "Test input", at, JsonSerializer.Serialize(frame)));
        db.SystemEvents.Add(new SystemEvent(Guid.NewGuid(), "Information", "Unrelated", "Not a replay input", at, "{}"));
        await db.SaveChangesAsync();
        var store = new EfReplayObservedInputStore(db, TimeProvider.System);
        var read = await store.ReadAsync(new(2026, 12, 3), "nifty", CancellationToken.None);
        Assert.Equal(frame.Hash, Assert.Single(read).Hash);
        var audit = await store.AuditAsync(new(2026, 12, 3), "all", CancellationToken.None);
        Assert.Equal(3, audit.Markets.Count);
        Assert.Equal(1, audit.Markets.Single(x => x.Market == "nifty").Frames);
        Assert.Equal(0, audit.Markets.Single(x => x.Market == "sensex").Frames);
        Assert.All(audit.Markets, x => Assert.False(x.InputIntegrity.CompleteInputJournal));
        Assert.Empty(await store.ReadAsync(new(2026, 12, 4), "nifty", CancellationToken.None));
        Assert.Equal(2, await db.SystemEvents.CountAsync());
    }
}
