using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task FirstProtectionReadExcludesOldHistoryAndRecoversTheCommittedFloor()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (signal, _) = await fixture.AddNiftyAsync();
        var start = signal.MarketDataTimestampUtc;
        var id = Guid.NewGuid();
        var outcome = NiftyProtectionHistory.Outcome(id);
        await using (var scope = fixture.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            // Same market, an unrelated signal and even an invalid pre-signal receipt must not match.
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", signal.InstrumentId, start.AddDays(-1),
                outcome, 0, """{"effectiveStop":110}"""));
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "sensex", signal.InstrumentId, start.AddMinutes(2),
                outcome, 0, """{"effectiveStop":125}"""));
            await db.SaveChangesAsync();
            Assert.Null(await NiftyProtectionHistory.Latest(db, id, start).FirstOrDefaultAsync());
            // A pre-existing legacy receipt remains recoverable without an original signal row.
            Assert.Contains("110", await NiftyProtectionHistory.Latest(db, id).SingleAsync());

            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", signal.InstrumentId, start,
                outcome, 0, """{"effectiveStop":92}"""));
            await db.SaveChangesAsync();
            Assert.Contains("92", await NiftyProtectionHistory.Latest(db, id, start).SingleAsync());
        }
        fixture.Clock.Now = fixture.Clock.Now.AddDays(3);
        await using var restarted = fixture.Services.CreateAsyncScope();
        var fresh = restarted.ServiceProvider.GetRequiredService<TradingDbContext>();
        var paper = await NiftyProtectionHistory.Latest(fresh, signal.Id, start).SingleAsync();
        var live = await NiftyProtectionHistory.Latest(fresh, signal.Id).SingleAsync();
        Assert.Equal(paper, live);
        Assert.True(AutomaticLiveExecutionService.TryReadDesiredStop(paper, out var stop));
        Assert.Equal(103m, stop);
    }

    [DockerFact]
    public async Task PendingStopWriteCannotBlockTheFastExitOrExposeAnUncommittedStop()
    {
        await using var f = await Fixture.CreateAsync();
        var (signal, option) = await f.AddNiftyAsync();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", signal.InstrumentId, f.Clock.Now,
            NiftyProtectionHistory.Outcome(signal.Id), 0, """{"effectiveStop":108}"""));
        await db.SaveChangesAsync();
        f.Observe(option, 107, 105); // Above 103 committed, below 108 uncommitted.
        await f.Nifty.ProtectCommittedStopsAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(await db.PaperTradeResults.ToArrayAsync());
        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        f.Observe(option, 104, 102);
        await f.Nifty.ProtectCommittedStopsAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(102, (await db.PaperTradeResults.SingleAsync()).ExitPrice);
        await tx.RollbackAsync();
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
    }
}
