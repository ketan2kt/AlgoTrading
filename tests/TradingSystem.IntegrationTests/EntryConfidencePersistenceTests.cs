using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Auditing;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed class EntryConfidencePersistenceTests
{
    [DockerFact]
    public Task SignalJournalLookupRetainsVersionAndDuplicateBoundaries() =>
        PostgreSqlPersistenceTests.WithDailyDatabaseAsync(async connection =>
        {
            var options = new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection).Options;
            await using var db = new TradingDbContext(options, TimeProvider.System);
            await db.Database.EnsureCreatedAsync();
            var at = new DateTimeOffset(2026, 12, 17, 5, 10, 0, TimeSpan.Zero);
            var index = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, at);
            db.Instruments.Add(index);
            await db.SaveChangesAsync();
            var audit = new EfPaperLifecycleAuditStore(db, new EfAuditWriter(db), TimeProvider.System);
            var first = new StrategySignal(Guid.NewGuid(), "journal-test", "1", index.Id, Direction.Sell,
                SignalEntryType.Market, 25000, 25100, 24900, 1, .7m, MarketRegime.StrongBearishTrend,
                [], [], at, at.AddMinutes(1));
            var next = first with { SignalId = Guid.NewGuid() };
            var changed = first with { SignalId = Guid.NewGuid(), StrategyVersion = "2" };
            foreach (var signal in new[] { first, first, next, changed, changed })
            {
                db.ChangeTracker.Clear();
                await audit.PersistSignalAsync(signal, default);
            }

            Assert.Equal(1, await db.Strategies.CountAsync());
            Assert.Equal(2, await db.StrategyVersions.CountAsync());
            var ids = await db.Signals.ToDictionaryAsync(s => s.Id, s => s.StrategyVersionId);
            Assert.Equal(3, ids.Count);
            Assert.Equal(ids[first.SignalId], ids[next.SignalId]);
            Assert.NotEqual(ids[first.SignalId], ids[changed.SignalId]);
        });

    [DockerFact]
    public Task BothEntryPathsRetainTheirOriginalScoreAndDailyNetAfterRestart() =>
        PostgreSqlPersistenceTests.WithDailyDatabaseAsync(VerifyAsync);

    private static async Task VerifyAsync(string connection)
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(connection).Options;
        var at = new DateTimeOffset(2026, 12, 17, 5, 10, 0, TimeSpan.Zero);
        var nifty = EntryConfidenceReview.Intraday("nifty", at, at, Direction.Sell,
            null, null, null, 100, 90, 110, 650, 99, 100);
        var sensex = EntryConfidenceReview.Intraday("sensex", at, at, Direction.Buy,
            null, null, null, 100, 90, 110, 200, 95, 100);
        await using (var db = new TradingDbContext(options, TimeProvider.System))
        {
            await db.Database.MigrateAsync();
            var index = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, at);
            var pe = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26DEC25000PE", InstrumentSegment.FuturesAndOptions, InstrumentType.PutOption, at);
            var sx = new Instrument(Guid.NewGuid(), "BSE", "SENSEX", InstrumentSegment.Cash, InstrumentType.Index, at);
            var ce = new Instrument(Guid.NewGuid(), "BSE", "SENSEX26DEC80000CE", InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, at);
            db.Instruments.AddRange(index, pe, sx, ce);
            await db.SaveChangesAsync();
            var audit = new EfPaperLifecycleAuditStore(db, new EfAuditWriter(db), TimeProvider.System);
            var signal = new StrategySignal(Guid.NewGuid(), "entry-test", "1", index.Id, Direction.Sell, SignalEntryType.Market,
                25000, 25100, 24900, 1, .7m, MarketRegime.StrongBearishTrend, [], [], at, at.AddMinutes(1));
            await audit.PersistSignalAsync(signal, default);
            var proposal = new PaperOptionExecutionProposal(pe.Id, pe.TradingSymbol, "PutOption", new(2026,12,29),
                25000, 65, 10, 100, 90, 110) { EntryConfidence = nifty };
            await audit.PersistRiskDecisionAsync(signal.SignalId, new(true,650,90,110,[],6500,65000), default, proposal);
            db.PaperTradeResults.Add(new(Guid.NewGuid(), signal.SignalId, pe.Id, pe.TradingSymbol,
                650, 100, 105, 3250, 250, "{}", 3000, "Target", at.AddMinutes(10)));
            var position = new MarketPaperPosition(Guid.NewGuid(), "sensex", sx.Id, ce.Id, "Continuation",
                Direction.Buy, 200, 100, 90, 110, at) { EntryConfidenceJson = sensex.ToJson() };
            db.MarketPaperPositions.Add(position);
            await db.SaveChangesAsync();
            position.Mark(109, 104, at.AddMinutes(1));
            position.Close(104, 100, "StopLossHit", at.AddMinutes(5));
            await db.SaveChangesAsync();
        }
        await using var fresh = new TradingDbContext(options, TimeProvider.System);
        var risk = await fresh.RiskDecisions.AsNoTracking().SingleAsync();
        Assert.True(AutomaticLiveExecutionService.TryReadOptionProposal(risk.SnapshotJson, out var mirror));
        Assert.Equal((100m, 90m, 110m), (mirror.EntryPrice, mirror.StopLoss, mirror.Target));
        Assert.Equal(650, risk.ApprovedQuantity);
        var report = await new EfDailyTradingDiagnosticsReader(fresh, TimeProvider.System)
            .ReadAsync(new(2026, 12, 17), "all", default);
        Assert.Equal(2, report.Trades.Count);
        Assert.Equal(nifty.ToJson(), report.Trades.Single(x => x.Market == "NIFTY").EntryConfidence?.ToJson());
        Assert.Equal(sensex.ToJson(), report.Trades.Single(x => x.Market == "SENSEX").EntryConfidence?.ToJson());
        Assert.Equal(3700m, report.Summary.NetRealisedPnl);
    }
}
