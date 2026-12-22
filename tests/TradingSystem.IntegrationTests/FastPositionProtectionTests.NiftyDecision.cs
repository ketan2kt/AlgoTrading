using System.Reflection;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task NiftyDecisionUsesConfirmedMinutesBeforeBackfillAndOnlyOnce()
    {
        await using var f = await Fixture.CreateAsync();
        var end = f.Clock.Now;
        var open = end.AddMinutes(-1);
        var index = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, end);
        var future = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26DECFUT",
            InstrumentSegment.FuturesAndOptions, InstrumentType.Future, end);
        future.UpdateBrokerMetadata("8321", "NSE-NIFTY26DECFUT", new(2026,12,29), null, 65, .05m);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        db.Instruments.AddRange(index, future);
        void Add(Instrument asset, DateTimeOffset at) => db.Candles.Add(new(Guid.NewGuid(), asset.Id, at,
            60, 25000, 25005, 24995, 25000, asset == future ? 500 : 0, "Upstox"));
        for (var at = end.AddMinutes(-48); at < open; at = at.AddMinutes(1))
        {
            Add(index, at);
            Add(future, at);
        }
        await db.SaveChangesAsync();
        var source = f.Services.GetRequiredService<PaperDataSource>();
        await source.InitializeAsync(default);
        var feed = f.Services.GetRequiredService<NiftyDecisionFeed>();
        feed.Track(future);
        feed.Bind("NSE_FO|8321");
        var run = typeof(AutomatedPaperTradingService).GetMethod("RunCycleAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task Cycle() => (Task)run.Invoke(f.Nifty, [CancellationToken.None])!;
        // Block the actual startup query on this fixture's private database.
        // The serial lane must return without a decision and recover after unlock.
        await using (var blocked = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlRawAsync("LOCK TABLE trading.instruments IN ACCESS EXCLUSIVE MODE");
            await Cycle().WaitAsync(TimeSpan.FromSeconds(6));
            await blocked.RollbackAsync();
        }
        Assert.False(await db.MarketStrategyAudits.AnyAsync());
        await Cycle();
        Assert.False(await db.MarketStrategyAudits.AnyAsync());
        Assert.Equal("Groww", source.Source);
        source.RecordReady("NIFTY", "Upstox");
        foreach (var delay in new[] { 100, 205 })
        {
            f.Clock.Now = end.AddMilliseconds(delay);
            feed.ObserveSpot(f.Clock.Now, f.Clock.Now, 25000);
            feed.ObserveBar(NiftyDecisionFeed.CashKey, open, f.Clock.Now, 25000, 25005, 24995, 25000, 0);
            feed.ObserveBar("NSE_FO|8321", open, f.Clock.Now, 25000, 25005, 24995, 25000, 500);
        }
        Assert.True(await feed.WaitAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        await Cycle();
        Assert.Equal("Upstox", source.Source);
        Assert.Equal("Groww", source.GetSource("SENSEX"));
        var decisions = db.MarketStrategyAudits.Where(x => x.Outcome == "DecisionSnapshot:v2");
        Assert.False(await decisions.AnyAsync());
        Add(index, end.AddDays(-1));
        await db.SaveChangesAsync();
        await Cycle();
        Assert.Equal(end, (await decisions.SingleAsync()).CandleTimeUtc);
        Assert.False(await db.Candles.AnyAsync(x => x.OpenTimeUtc == open));
        Add(index, open);
        Add(future, open);
        await db.SaveChangesAsync();
        f.Clock.Now = end.AddSeconds(4);
        await Cycle();
        Assert.Equal(1, await decisions.CountAsync());
        Assert.False(await db.Signals.AnyAsync());

        // The next cash bar commits first. The one-second latency target must
        // never turn into permission to use the preceding futures volume.
        var next = end.AddMinutes(1);
        Add(index, end);
        await db.SaveChangesAsync();
        f.Clock.Now = next.AddMilliseconds(1350);
        feed.ObserveSpot(f.Clock.Now, f.Clock.Now, 25000);
        await Cycle();
        Assert.Equal(1, await decisions.CountAsync());
        db.Candles.Add(new(Guid.NewGuid(), future.Id, end, 60, 25000, 25005, 24995, 25000, 0, "Upstox"));
        await db.SaveChangesAsync();
        f.Clock.Now = next.AddMilliseconds(1450);
        await Cycle();
        Assert.Equal(1, await decisions.CountAsync());
        foreach (var delay in new[] { 1500, 1605 })
        {
            f.Clock.Now = next.AddMilliseconds(delay);
            feed.ObserveSpot(f.Clock.Now, f.Clock.Now, 25000);
            feed.ObserveBar(NiftyDecisionFeed.CashKey, end, f.Clock.Now, 25000, 25005, 24995, 25000, 0);
            feed.ObserveBar("NSE_FO|8321", end, f.Clock.Now, 25000, 25005, 24995, 25000, 500);
        }
        var stop = new EfPaperKillSwitchService(db, f.Clock);
        await stop.SetAsync(true, "test", "test", default);
        await Cycle();
        Assert.Equal(1, await decisions.CountAsync());
        await stop.SetAsync(false, "test", "test", default);
        await Cycle();
        await Cycle();
        Assert.Equal(2, await decisions.CountAsync());
        Assert.Equal(1, await decisions.CountAsync(x => x.CandleTimeUtc == next));
        Assert.Equal(0, (await db.Candles.AsNoTracking().SingleAsync(c =>
            c.InstrumentId == future.Id && c.OpenTimeUtc == end)).Volume);
        Assert.Equal(0, f.Lots.ReadCount);

        // Fresh spot after a pause must not trigger evaluation on a matching but
        // outdated pair of cash/futures bars. Then recover once on the right pair.
        Add(index, next);
        Add(future, next);
        await db.SaveChangesAsync();
        f.Clock.Now = next.AddMinutes(2).AddSeconds(1);
        feed.ObserveSpot(f.Clock.Now, f.Clock.Now, 25000);
        await Cycle().WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(2, await decisions.CountAsync());
        Add(index, next.AddMinutes(1));
        Add(future, next.AddMinutes(1));
        await db.SaveChangesAsync();
        await Cycle().WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(3, await decisions.CountAsync());
        Assert.Equal(1, await decisions.CountAsync(x => x.CandleTimeUtc == next.AddMinutes(2)));
        Assert.Equal(0, f.Lots.ReadCount);
    }

    [DockerFact]
    public async Task NiftyQuoteRecoveryRequiresAnUnexpiredUnsubmittedCheckpointAndHasOneOwner()
    {
        await using var f = await Fixture.CreateAsync();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var store = new EfPaperLifecycleAuditStore(db, new Audit(), f.Clock);
        foreach (var side in new[] { Direction.Buy, Direction.Sell })
        foreach (var test in new[] { "restart", "legacy", "expired", "submitted", "risk", "sealed", "race" })
        {
            var at = f.Clock.Now;
            var contract = Guid.NewGuid();
            var signal = new StrategySignal(Guid.NewGuid(), "example", "1", Guid.NewGuid(), side,
                SignalEntryType.Market, 200, 180, 220, 1, .8m, default, [], [], at, at.AddSeconds(10));
            if (test != "legacy") AutomatedPaperTradingService.NiftyQuoteRecovery.Stage(db, signal, contract);
            await store.PersistSignalAsync(signal, default);
            var row = await db.Signals.AsNoTracking().SingleAsync(x => x.Id == signal.SignalId);
            if (test == "sealed")
                Assert.True(await AutomatedPaperTradingService.NiftyQuoteRecovery.SealAsync(db, signal, false, default));
            if (test == "submitted")
                db.PaperBrokerEvents.Add(new(Guid.NewGuid(), side == Direction.Buy ? 1 : 2,
                    "Submitted", $"{row.Id:N}-ENTRY", "{}", at));
            if (test == "risk")
                db.RiskDecisions.Add(new(Guid.NewGuid(), row.Id, false, 0, "[]", "{}", at));
            await db.SaveChangesAsync();
            var now = at.AddSeconds(test == "expired" ? 10 : 1);
            var take = AutomatedPaperTradingService.NiftyQuoteRecovery.TakeAsync(db, row, now, default);
            if (test == "race")
            {
                await using var other = f.Services.CreateAsyncScope();
                var competing = other.ServiceProvider.GetRequiredService<TradingDbContext>();
                var won = await AutomatedPaperTradingService.NiftyQuoteRecovery.SealAsync(competing, signal, false, default);
                Assert.NotEqual(won, await take != null);
            }
            else if (test == "restart")
            {
                var retry = Assert.IsType<AutomatedPaperTradingService.NiftyRecheck>(await take);
                Assert.True(retry.QuoteClaimed);
                Assert.True(retry.Matches(signal, contract, now));
                Assert.False(retry.Matches(signal, Guid.NewGuid(), now));
                Assert.False(retry.Matches(signal, contract, signal.ExpiresAtUtc));
            }
            else Assert.Null(await take);
            Assert.Null(await AutomatedPaperTradingService.NiftyQuoteRecovery.TakeAsync(db, row, now, default));
        }
    }
}
