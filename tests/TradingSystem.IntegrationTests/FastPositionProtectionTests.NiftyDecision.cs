using System.Reflection;
using TradingSystem.Application.Execution;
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
    private sealed class RejectedRoutes : ITradingStrategy
    {
        public string StrategyId => "audit-test";
        public string Version => "1";
        public StrategySignal? Evaluate(StrategyEvaluationContext c) => null;
        public StrategyEvaluationResult EvaluateDetailed(StrategyEvaluationContext c) => new(null, []);
        public IReadOnlyList<StrategyScan> Scan(StrategyEvaluationContext c)
        {
            StrategyScan Pick(string id, Direction side, int offset) => new(id, new(
                new(Guid.NewGuid(), id, Version, c.InstrumentId, side, SignalEntryType.Market, c.CurrentPrice,
                    24990, 25020, 2, .85m, c.Regime, [], [], c.ObservedAtUtc.AddMinutes(offset), c.ObservedAtUtc), []));
            return [Pick("call-test", Direction.Buy, 0), Pick("put-test", Direction.Sell, -1),
                new("other-test", new(null, ["Pattern not present."]))];
        }
    }

    [DockerFact]
    public Task NiftyStoresEachIndependentRejectionBesideDiscoveryFailures() => VerifyNiftyInputsAsync(false);

    [DockerFact]
    public Task NiftyBoundedInputRechecksFreshControlsWithoutWaitingForLateRead() => VerifyNiftyInputsAsync(true);

    private static async Task VerifyNiftyInputsAsync(bool stallControls)
    {
        await using var f = await Fixture.CreateAsync(portfolio: new RejectedRoutes());
        var end = f.Clock.Now;
        var index = new Instrument(Guid.NewGuid(),"NSE","NIFTY",InstrumentSegment.Cash,InstrumentType.Index,end);
        var future = new Instrument(Guid.NewGuid(),"NSE","NIFTY26DECFUT",InstrumentSegment.FuturesAndOptions,
            InstrumentType.Future,end);
        future.UpdateBrokerMetadata("8321","NSE-NIFTY26DECFUT",new(2026,12,29),null,65,.05m);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        db.Instruments.AddRange(index,future);
        void Add(Instrument asset, DateTimeOffset at) => db.Candles.Add(new(Guid.NewGuid(),asset.Id,at,
            60,25000,25005,24995,25000,asset == future ? 500 : 0,"Groww"));
        Add(index,end.AddDays(-1));
        for (var at = end.AddMinutes(-48); at < end; at = at.AddMinutes(1))
        {
            Add(index,at);
            Add(future,at);
        }
        await db.SaveChangesAsync();
        await f.Services.GetRequiredService<PaperDataSource>().InitializeAsync(default);
        var feed = f.Services.GetRequiredService<NiftyDecisionFeed>().For("Groww");
        f.Clock.Now = end.AddMilliseconds(300);
        feed.ObserveSpot(f.Clock.Now,f.Clock.Now,25000);
        var run = typeof(AutomatedPaperTradingService).GetMethod("RunCycleAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task Cycle() => (Task)run.Invoke(f.Nifty, [CancellationToken.None])!;
        try
        {
            if (stallControls)
            {
                f.Stall.Table = "application_settings";
                var first = Cycle();
                await f.Stall.Began.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await first.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.Empty(await db.StrategyEvaluations.ToArrayAsync());
                Assert.Empty(f.Journal.Records);
            }
            await Cycle();
        }
        finally { f.Stall.Release.TrySetResult(); }
        var saved = await db.StrategyEvaluations.SingleAsync(x => x.Outcome == "NoSignal");
        var audits = await db.MarketStrategyAudits.Where(x => x.Outcome == "DecisionSnapshot:v2" ||
            x.Outcome == "EntryStage:NoSignal").Select(x => x.ReasonsJson).ToListAsync();
        Assert.Equal(2, audits.Count);
        foreach (var json in audits.Append(saved.FailedConditionsJson))
        {
            Assert.Contains("call-test CE: SignalExpired", json);
            Assert.Contains("put-test PE: SignalCandleMismatch", json);
            Assert.Contains("other-test: Pattern not present.", json);
        }
        Assert.False(await db.Signals.AnyAsync());
    }

    private sealed class FailAuditOnce : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        internal string? Outcome { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Outcome != null && eventData.Context!.ChangeTracker.Entries<MarketStrategyAudit>()
                    .Any(e => e.State == EntityState.Added && e.Entity.Outcome == Outcome))
            {
                Outcome = null;
                throw new TimeoutException("One pre-decision write failed.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [DockerFact]
    public async Task NiftyLotsRecoverOnlyTheReadForTheOriginalUnexpiredEntry()
    {
        await using var f = await Fixture.CreateAsync();
        var at = f.Clock.Now;
        foreach (var side in new[] { Direction.Buy, Direction.Sell })
        foreach (var test in new[] { "normal", "timeout", "database", "slow", "twice", "deadline", "opportunity",
            "nextMinute", "duringRetry", "cancel", "invalid", "permanent" })
        {
            f.Clock.Now = at;
            var signal = new StrategySignal(Guid.NewGuid(), "example", "1", Guid.NewGuid(), side,
                SignalEntryType.Market, 200, 180, 220, 1, .8m, default, [], [], at, at.AddSeconds(90))
            {
                Opportunity = new("nifty", "example", side, EntryOpportunityPlaybook.Continuation, at,
                    at.AddSeconds(test == "opportunity" ? 1 : 90), 200, 180, 220, 180,
                    new(1, 1, 1, 1, 1, 1, false), false)
            };
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var calls = 0;
            f.Lots.Read = async token =>
            {
                calls++;
                if (test == "permanent") throw new InvalidOperationException("configuration");
                if (test == "cancel") { stop.Cancel(); token.ThrowIfCancellationRequested(); }
                if (test == "invalid") return new(0, 2);
                if (test == "twice") throw new TimeoutException();
                if (calls == 1 && test != "normal")
                {
                    if (test == "database") throw new Npgsql.NpgsqlException("transient", new TimeoutException());
                    if (test == "slow") await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    if (test == "deadline") f.Clock.Now = signal.ExpiresAtUtc;
                    if (test == "nextMinute") f.Clock.Now = at.AddMinutes(1);
                    if (test == "opportunity") f.Clock.Now = at.AddSeconds(2);
                    throw new TimeoutException();
                }
                if (test == "duringRetry") f.Clock.Now = signal.ExpiresAtUtc;
                return new(3, 2);
            };
            Task<int?> Read() => f.Nifty.ReadEntryLotsAsync(signal, stop.Token);
            if (test == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Read);
            else if (test == "permanent") await Assert.ThrowsAsync<InvalidOperationException>(Read);
            else if (test is "normal" or "timeout" or "slow" or "database") Assert.Equal(3, await Read());
            else Assert.Null(await Read());
            Assert.Equal(test is "timeout" or "slow" or "database" or "twice" or "duringRetry" ? 2 : 1, calls);
            Assert.Empty(f.Journal.Records);
        }
    }

    [DockerFact]
    public async Task BoundaryReadsRetainTheOriginalPricesAndProviderIsolation()
    {
        await using var f = await Fixture.CreateAsync();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var end = f.Clock.Now;
        Task<MultiMarketPaperTradingService.PeerClose[]> Read(string source) =>
            MultiMarketPaperTradingService.PeerClosesAsync(db, source, end, default);
        Assert.Empty(await Read("Groww"));
        var index = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, end);
        db.Instruments.Add(index);
        await db.SaveChangesAsync();
        var absent = Assert.Single(await Read("Groww"));
        Assert.Equal(index.Id, absent.Instrument);
        Assert.Null(absent.Open);
        Assert.Null(absent.Price);
        foreach (var source in new[] { "Groww", "Upstox" })
        {
            for (var i = 0; i <= 17; i++)
            {
                var price = (source == "Groww" ? 25000m : 25100m) + i;
                db.Candles.Add(new(Guid.NewGuid(), index.Id, end.AddMinutes(-i),
                    60, price, price + 2, price - 1, price + 1, 0, source));
            }
            await db.SaveChangesAsync();
            var old = await db.Candles.AsNoTracking().Where(c => c.InstrumentId == index.Id &&
                c.Source == source && c.IntervalSeconds == 60 && c.OpenTimeUtc < end)
                .OrderByDescending(c => c.OpenTimeUtc).Take(2500).OrderBy(c => c.OpenTimeUtc).ToListAsync();
            var projected = await NiftyDecisionReads.PreviousAsync(db, index.Id, source, 60, end, default);
            Assert.Equal(old.Select(c => new StrategyPriceBar(c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close)), projected);
            var rows = await Read(source);
            Assert.Equal(16, rows.Length);
            Assert.Equal(old.TakeLast(16).Select(c => new MultiMarketPaperTradingService.PeerClose(index.Id,
                c.OpenTimeUtc, c.Close)), rows.OrderBy(c => c.Open));
        }
    }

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
        await NiftyDecisionReads.PrimeAsync(db, CancellationToken.None);
        Assert.Empty(db.ChangeTracker.Entries());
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
        f.Fault.Outcome = "DecisionSnapshot:v2";
        await Assert.ThrowsAsync<TimeoutException>(Cycle);
        Assert.Null(f.Fault.Outcome);
        Assert.False(await decisions.AnyAsync());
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
            if (test == "restart")
            {
                var other = signal with { SignalId = Guid.NewGuid(), StrategyId = "second" };
                AutomatedPaperTradingService.NiftyQuoteRecovery.Stage(db, other, Guid.NewGuid());
                await store.PersistSignalAsync(other, default);
                Assert.True(await AutomatedPaperTradingService.NiftyQuoteRecovery.SealAsync(db, other, false, default));
            }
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
                var sameMinute = await db.Signals.AsNoTracking().Where(x =>
                    x.InstrumentId == signal.InstrumentId && x.MarketDataTimestampUtc == at).ToListAsync();
                Assert.Equal(2, sameMinute.Count);
                Assert.False(AutomatedPaperTradingService.NiftyRecheck.AlreadyDecided(sameMinute, at, retry));
                Assert.True(AutomatedPaperTradingService.NiftyRecheck.AlreadyDecided(sameMinute, at, null));
                Assert.True(retry.Matches(signal, contract, now));
                Assert.False(retry.Matches(signal, Guid.NewGuid(), now));
                Assert.False(retry.Matches(signal, contract, signal.ExpiresAtUtc));
            }
            else Assert.Null(await take);
            Assert.Null(await AutomatedPaperTradingService.NiftyQuoteRecovery.TakeAsync(db, row, now, default));
        }
    }
}
