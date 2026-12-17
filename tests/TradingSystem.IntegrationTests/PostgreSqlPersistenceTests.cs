using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure;
using TradingSystem.Infrastructure.Persistence;
using Xunit;

namespace TradingSystem.IntegrationTests;

public sealed class PostgreSqlPersistenceTests
{
    [DockerFact]
    public async Task PullbackSurvivesBothVersionColumnsAndSignalRecovery()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        await using var provider = CreatePaperProvider(container.GetConnectionString());
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await db.Database.MigrateAsync();
        var at = new DateTimeOffset(2026, 12, 14, 7, 39, 0, TimeSpan.Zero);
        var instrument = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, at);
        db.Instruments.Add(instrument);
        await db.SaveChangesAsync();
        var context = new StrategyEvaluationContext(instrument.Id, at, 25850m, 25960m, 25890m,
            1.2m, MarketRegime.StrongBearishTrend, Direction.Sell, .8m, true, true, null, 0);
        var signal = EarlyContinuationEntryPolicy.ToSignal(context, new(Direction.Sell, .8m, 25880m, 25796m, []));
        var counts = await TradingSystem.Infrastructure.Execution.AutomatedPaperTradingService.ReadinessQuery(
            db, instrument.Id, "Groww", at.AddHours(-3), at.AddHours(2), new DateOnly(2026,12,14),60).SingleAsync();
        Assert.Null(counts.Future);
        Assert.Equal(0, counts.Futures);
        db.StrategyEvaluations.Add(new StrategyEvaluation(Guid.NewGuid(), signal.StrategyId, signal.StrategyVersion,
            instrument.Id, at, 25850, 25960, 25890, 25900, 25860, 25870, .2m, 1.2m,
            signal.Regime, signal.Direction, .8m, "OptionOpenInterestAccepted", "[]", signal.SignalId,
            null, null, null, null, null, at));
        await db.SaveChangesAsync();
        var audit = new TradingSystem.Infrastructure.Execution.EfPaperLifecycleAuditStore(db,
            new TradingSystem.Infrastructure.Auditing.EfAuditWriter(db), TimeProvider.System);
        await audit.PersistSignalAsync(signal, CancellationToken.None);
        db.ChangeTracker.Clear();
        var saved = NiftySignalRecoveryPolicy.Recover(await db.Signals.SingleAsync());
        Assert.Equal(signal.StrategyId, saved.StrategyId);
        Assert.Equal(signal.StrategyVersion, saved.StrategyVersion);
        Assert.Equal(saved.StrategyVersion, (await db.StrategyEvaluations.SingleAsync()).StrategyVersion);
        Assert.Equal(saved.StrategyVersion, (await db.StrategyVersions.SingleAsync()).Version);
    }

    [DockerFact]
    public async Task ExternalLiveExitJournalSurvivesRestartWithoutChangingPaperOrReplay()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        var options = new DbContextOptionsBuilder<TradingDbContext>().UseNpgsql(container.GetConnectionString()).Options;
        var at = new DateTimeOffset(2026,11,23,4,0,0,TimeSpan.Zero);
        var intent = new LiveExecutionIntent(Guid.NewGuid(),"NIFTY",Guid.NewGuid(),"NIFTY",Guid.NewGuid(),
            Direction.Buy,100,100,90,120,"LE-test",at);
        intent.Submitted("entry",at); intent.Filled(100,100); intent.Protected("stop",at);
        await using (var db = new TradingDbContext(options,TimeProvider.System))
        {
            await db.Database.MigrateAsync();
            db.LiveExecutionIntents.Add(intent); await db.SaveChangesAsync();
            intent.BeginExternalReconciliation(); await db.SaveChangesAsync();
        }
        var evidence = System.Text.Json.JsonSerializer.Serialize(new[] { new ExternalExitFill("manual",40,125,at.AddMinutes(1)) });
        await using (var db = new TradingDbContext(options,TimeProvider.System))
        {
            var restored = await db.LiveExecutionIntents.SingleAsync();
            Assert.True(restored.ExternalReconciliationPending); Assert.Equal(100,restored.FilledQuantity);
            restored.CompleteExternalReconciliation(40,60,evidence,at.AddMinutes(1)); await db.SaveChangesAsync();
        }
        await using (var db = new TradingDbContext(options,TimeProvider.System))
        {
            var restored = await db.LiveExecutionIntents.SingleAsync();
            Assert.False(restored.ExternalReconciliationPending); Assert.Equal(60,restored.FilledQuantity);
            Assert.Equal(evidence,restored.ExternalExitEvidenceJson); Assert.Equal(40,restored.ExternalExitQuantity);
            Assert.Empty(await db.MarketPaperPositions.ToArrayAsync()); Assert.Empty(await db.PaperBrokerEvents.ToArrayAsync());
        }
    }

    [DockerFact]
    public async Task GrowwTokenRenewalCoordinatesHostsAndRetainsBackoffAfterRestart()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseNpgsql(container.GetConnectionString(), pg => pg.EnableRetryOnFailure(3)).Options;
        await using (var migrate = new TradingDbContext(options, TimeProvider.System))
            await migrate.Database.MigrateAsync(CancellationToken.None);
        async Task<TradingSystem.Infrastructure.Broker.Groww.GrowwRenewalClaim> Claim()
        {
            await using var db = new TradingDbContext(options, TimeProvider.System);
            return await new TradingSystem.Infrastructure.Broker.Groww.GrowwTokenRenewalGate(db, TimeProvider.System)
                .ClaimAsync(CancellationToken.None);
        }
        var hosts = await Task.WhenAll(Claim(), Claim());
        var owner = Assert.Single(hosts, c => c.Owner.HasValue).Owner!.Value;
        Assert.Single(hosts, c => !c.Owner.HasValue);
        var retryAfter = DateTimeOffset.UtcNow.AddHours(1);
        await using (var complete = new TradingDbContext(options, TimeProvider.System))
            await new TradingSystem.Infrastructure.Broker.Groww.GrowwTokenRenewalGate(complete, TimeProvider.System)
                .CompleteAsync(owner, false, 429, retryAfter, CancellationToken.None);
        var restarted = await Claim();
        Assert.Null(restarted.Owner);
        Assert.Equal(retryAfter, restarted.NextAttemptAtUtc);
        Assert.Contains("rate-limited", restarted.Reason, StringComparison.Ordinal);
        // An old worker cannot erase a later owner's reservation/backoff.
        await using (var stale = new TradingDbContext(options, TimeProvider.System))
            await new TradingSystem.Infrastructure.Broker.Groww.GrowwTokenRenewalGate(stale, TimeProvider.System)
                .CompleteAsync(Guid.NewGuid(), true, 200, null, CancellationToken.None);
        Assert.Null((await Claim()).Owner);
    }

    private static readonly string[] AcceptedEntryReasons = ["Accepted breakout"];
    [DockerFact]
    public Task DailyProfitReviewReadsBothMarketsWithoutTradingOrArchiveCalls() =>
        WithDailyDatabaseAsync(VerifyDailyReportAsync);

    internal static async Task WithDailyDatabaseAsync(Func<string, Task> verify)
    {
        if (Environment.GetEnvironmentVariable("PAPER_BACKUP_TEST_CONNECTION") is { } local)
        {
            var connection = new Npgsql.NpgsqlConnectionStringBuilder(local);
            if (connection.Host != "127.0.0.1") throw new InvalidOperationException("Loopback database required.");
            connection.Database = "daily_test_" + Guid.NewGuid().ToString("N");
            await verify(connection.ConnectionString);
            return;
        }
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        await verify(container.GetConnectionString());
    }

    internal static async Task VerifyDailyReportAsync(string connectionString)
    {
        await using var provider = CreatePaperProvider(connectionString);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await db.Database.MigrateAsync(CancellationToken.None);
        var at = new DateTimeOffset(2026, 11, 13, 4, 0, 0, TimeSpan.Zero);
        foreach (var market in new[] { "nifty", "sensex" })
        {
            var symbol = market.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
            var underlying = new Instrument(Guid.NewGuid(), "NSE", symbol, InstrumentSegment.Cash, InstrumentType.Index, at);
            var option = new Instrument(Guid.NewGuid(), "NSE", symbol + "26NOV100CE", InstrumentSegment.FuturesAndOptions, InstrumentType.CallOption, at);
            db.Instruments.AddRange(underlying, option);
            // A session with candles but no trades must remain in the navigation catalog.
            db.Candles.Add(new(Guid.NewGuid(), underlying.Id, at.AddDays(-1), 60, 100, 101, 99, 100, 0, "Test"));
            db.Candles.Add(new(Guid.NewGuid(), underlying.Id, at, 60, 100, 101, 99, 100, 0, "Test"));
            var error = market switch
            {
                "nifty" => """{"reason":"Automation cycle failed (PostgresException/22001); new entries are blocked."}""",
                "sensex" => """{"evidence":{"sqlState":"53300"}}""",
                _ => """{"evidence":{"failure":{"exceptionType":"System.TimeoutException"}}}"""
            };
            var engine = "regular";
            db.SystemEvents.Add(new(Guid.NewGuid(), "Error", $"EngineEvidence.{market}.{engine}", "Failed", at,
                """{"status":"Faulted","phase":"Persistence","other":true,""" + error[1..]));
            db.SystemEvents.Add(new(Guid.NewGuid(), "Information", $"EngineEvidence.{market}.latency", "Slow", at,
                """{"status":"SlowCycle","phase":"Quote","evidence":{"elapsedMs":7132}}"""));
            db.SystemEvents.Add(new(Guid.NewGuid(), "Error", $"EngineEvidence.{market}.regular", "Other date", at.AddDays(1),
                """{"status":"Faulted"}"""));
            for (var i = 0; i < 101; i++)
                db.SystemEvents.Add(new(Guid.NewGuid(), "Information", $"EngineEvidence.{market}.regular", "OK",
                    at.AddSeconds(i+1), """{"status":"Scanning"}"""));
            var position = new MarketPaperPosition(Guid.NewGuid(), market, underlying.Id, option.Id,
                "Core", Direction.Buy, 100, 100, 90, 120, at);
            position.Mark(110, 90, at.AddMinutes(5));
            position.TakePartial(108, 40, 20, at.AddMinutes(6));
            position.Close(104, 30, "FailedSetupExit", at.AddMinutes(10));
            db.MarketPaperPositions.Add(position);
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, underlying.Id, at.AddMinutes(6),
                $"PartialProfit:{position.Id:N}", 1, """{"partialQuantity":40,"price":108}"""));
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, underlying.Id, at, "PaperPositionOpened", 1,
                System.Text.Json.JsonSerializer.Serialize(new { positionId = position.Id, reasons = AcceptedEntryReasons,
                    entryReview = new { setup = "Pullback", regime = "Trend", approvedUnits = 100,
                        configuredLots = 5, lotSize = 20, advisoryFraction = .5m, plannedRisk = 1000m },
                    location = "Prior resistance reclaimed", paperEntryRecordedAtUtc = at.AddSeconds(2) })));
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, underlying.Id, at.AddMinutes(15), $"PostExit5:{position.Id:N}", 0,
                System.Text.Json.JsonSerializer.Serialize(new { positionId = position.Id, horizonMinutes = 5,
                    observedPrice = 110, observedAtUtc = at.AddMinutes(15) })));
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, underlying.Id, at.AddMinutes(5),
                $"ProfitProtection:{position.Id:N}", 0,
                System.Text.Json.JsonSerializer.Serialize(new { positionId = position.Id,
                    effectiveStop = 101m, protectionStage = "ProfitLocked", observedAtUtc = at.AddMinutes(5).AddSeconds(2) })));
            if (market == "sensex")
            {
                // Morning protection must survive the latest-500 display cap.
                for (var i = 0; i < 501; i++)
                    db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, underlying.Id, at.AddMinutes(20).AddSeconds(i), "NoSignal", 0, "{}"));
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, underlying.Id, at, "EntryTimingRejected", 0, "{}"));
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, underlying.Id, at, "EntryStage:PaperPositionOpened", 0, "{}"));
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);
        var before = await db.MarketStrategyAudits.CountAsync();
        var reader = scope.ServiceProvider.GetRequiredService<TradingSystem.Application.Diagnostics.IDailyTradingDiagnosticsReader>();
        Assert.Equal(new DateOnly[] { new(2026, 11, 12), new(2026, 11, 13) },
            await reader.ReadSessionDatesAsync(new(2026, 11, 12), new(2026, 11, 13), CancellationToken.None));
        Assert.Equal(new DateOnly[] { new(2026, 11, 13) },
            await reader.ReadSessionDatesAsync(new(2026, 11, 13), new(2026, 11, 13), CancellationToken.None));
        var report = await reader.ReadAsync(new(2026, 11, 13), "all", CancellationToken.None);
        Assert.Equal(2, report.EngineHealth.Count);
        Assert.DoesNotContain(report.SystemEvents, e => e.Severity == "Error");
        foreach (var h in report.EngineHealth)
        {
            Assert.Equal("Attention", h.Status);
            Assert.Equal(2, h.Observations);
            var expected = h.Market switch { "nifty" => "22001", "sensex" => "53300", _ => "Timeout" };
            Assert.Contains(h.Issues, i => i.Code == expected && i.FirstAtUtc == at);
            Assert.Contains(h.Issues, i => i.Code == "SlowCycle" && i.MaxElapsedMs == 7132);
        }
        var singleMarket = await reader.ReadAsync(new(2026, 11, 13), "sensex", CancellationToken.None);
        Assert.All(singleMarket.Trades, trade => Assert.Null(trade.EntryConfidence));
        Assert.Equal("sensex", Assert.Single(singleMarket.EngineHealth).Market);
        Assert.NotNull(singleMarket.StrategyReview?.ExposureWarning);
        Assert.NotNull(report.StrategyReview);
        Assert.Equal(2,report.StrategyReview.Regular.Trades);
        Assert.Equal(2,report.StrategyReview.FullDespiteSuggestionCount);
        Assert.Equal(1020m,report.StrategyReview.Regular.Net);
        Assert.Equal(1020m,report.StrategyReview.BySetup.Sum(b => b.Net));
        Assert.All(report.StrategyReview.Entries, e =>
        {
            Assert.Equal("Matched",e.SizeStatus);
            Assert.Equal(100,e.FilledUnits);
            Assert.Equal("Pullback",e.Setup);
            Assert.Equal(.5m,e.AdvisoryFraction);
            Assert.Null(e.AlreadyOpen); // simultaneous timestamps, no ordering inferred
        });
        Assert.All(singleMarket.EngineEvidenceCoverage, c => Assert.StartsWith("EngineEvidence.sensex.", c.EngineKey));
        Assert.NotNull(report.ProfitReview);
        Assert.NotNull(report.CapitalSummary);
        Assert.Equal("Verified", report.CapitalSummary.Status);
        Assert.Equal(20000m, report.CapitalSummary.PeakCapitalUsed);
        Assert.Equal(1020m, report.CapitalSummary.NetRealisedPnl);
        Assert.Equal(5.1m, report.CapitalSummary.ReturnPercent);
        Assert.Null(report.Timeline); // no quote-archive load needed for capital
        Assert.Equal(2, report.Summary.AcceptedDecisionCount);
        Assert.Equal(1, report.Summary.RejectedDecisionCount);
        Assert.Equal(501, report.Summary.NoSetupDecisionCount);
        Assert.Equal(1, report.Summary.MirroredDecisionCount);
        Assert.All(report.Trades, t => {
            var receipt = Assert.Single(t.ProtectionReceipts);
            Assert.Equal(101m, receipt.StopPrice);
            Assert.Equal(at.AddMinutes(5).AddSeconds(2), receipt.AtUtc);
        });
        Assert.Equal(2, report.ProfitReview.Markets.Count);
        Assert.All(report.ProfitReview.Markets, m => { Assert.Equal(510m, m.NetPnl); Assert.Equal(440m, m.GrossGivebackSubtotal); });
        Assert.All(report.ProfitReview.Trades, t => {
            Assert.Equal(60, t.FinalExitUnits); Assert.Equal(360m, Assert.Single(t.FollowUps).GrossDifference);
            Assert.Contains("Prior resistance reclaimed", t.Entry.Reasons);
            Assert.Equal(at.AddSeconds(2), t.Entry.RecordedAtUtc);
        });
        Assert.Equal(before, await db.MarketStrategyAudits.CountAsync());
        Assert.Empty(await db.LiveExecutionIntents.ToArrayAsync());
    }

    [DockerFact]
    public async Task MigrationAndAuditPersistenceWorkAgainstPostgreSql()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);

        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseNpgsql(container.GetConnectionString())
            .Options;
        await using var context = new TradingDbContext(options, TimeProvider.System);
        await context.Database.MigrateAsync(CancellationToken.None);

        var settingId = Guid.NewGuid();
        context.ApplicationSettings.Add(new ApplicationSetting(
            settingId,
            TradingMode.Paper,
            "Risk.MaximumTradesPerDay",
            """{"value":3}""",
            DateTimeOffset.UtcNow));
        context.AuditLogs.Add(new AuditLog(
            Guid.NewGuid(),
            "integration-test",
            "Created",
            nameof(ApplicationSetting),
            settingId.ToString(),
            "persistence verification",
            "{}",
            """{"value":3}""",
            Guid.NewGuid().ToString(),
            DateTimeOffset.UtcNow));
        await context.SaveChangesAsync(CancellationToken.None);

        Assert.Equal(1, await context.ApplicationSettings.CountAsync());
        Assert.Equal(1, await context.AuditLogs.CountAsync());
    }

    [DockerFact]
    public async Task PaperBrokerStateIsReconstructedFromPostgreSqlAfterRestart()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        await using (var migrationContext = new TradingDbContext(
                         new DbContextOptionsBuilder<TradingDbContext>()
                             .UseNpgsql(container.GetConnectionString())
                             .Options,
                         TimeProvider.System))
        {
            await migrationContext.Database.MigrateAsync(CancellationToken.None);
        }

        var instrumentId = Guid.NewGuid();
        await using (var firstProvider = CreatePaperProvider(container.GetConnectionString()))
        {
            var gateway = firstProvider.GetRequiredService<IBrokerGateway>();
            var control = firstProvider.GetRequiredService<IPaperBrokerControl>();
            await gateway.SubmitAsync(new BrokerOrderRequest(
                "postgres-restart",
                instrumentId,
                Direction.Buy,
                7,
                22500m,
                3), CancellationToken.None);
            await control.ProcessNextFillAsync("postgres-restart", CancellationToken.None);
        }

        await using var restartedProvider = CreatePaperProvider(container.GetConnectionString());
        var restartedGateway = restartedProvider.GetRequiredService<IBrokerGateway>();
        var order = await restartedGateway.GetOrderAsync("postgres-restart", CancellationToken.None);
        var position = Assert.Single(
            await restartedGateway.GetPositionsAsync(CancellationToken.None));

        Assert.NotNull(order);
        Assert.Equal(OrderState.PartiallyFilled, order.State);
        Assert.Equal(3, order.FilledQuantity);
        Assert.Equal(instrumentId, position.InstrumentId);
        Assert.Equal(3, position.Quantity);
    }

    [DockerFact]
    public async Task GrowwTokenIsEncryptedAndCanBeRecoveredAfterRestart()
    {
        await using var container = new PostgreSqlBuilder("postgres:18.4-alpine").Build();
        await container.StartAsync(CancellationToken.None);
        await using (var migrationContext = new TradingDbContext(
                         new DbContextOptionsBuilder<TradingDbContext>()
                             .UseNpgsql(container.GetConnectionString())
                             .Options,
                         TimeProvider.System))
        {
            await migrationContext.Database.MigrateAsync(CancellationToken.None);
        }

        const string accessToken = "groww-integration-token-that-must-not-be-stored-plainly";
        await using var provider = CreatePaperProvider(container.GetConnectionString());
        await using (var scope = provider.CreateAsyncScope())
        {
            var vault = scope.ServiceProvider.GetRequiredService<IGrowwTokenVault>();
            var status = await vault.StoreAsync(
                accessToken,
                "integration-test",
                CancellationToken.None);

            Assert.True(status.IsConfigured);
            Assert.False(status.IsExpired);
        }

        await using (var verificationScope = provider.CreateAsyncScope())
        {
            var context = verificationScope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var persisted = await context.BrokerAccessTokenSecrets.SingleAsync();
            Assert.DoesNotContain(accessToken, persisted.ProtectedValue, StringComparison.Ordinal);
            Assert.NotEmpty(persisted.ProtectedValue);
            Assert.Equal(1, await context.AuditLogs.CountAsync());

            var vault = verificationScope.ServiceProvider.GetRequiredService<IGrowwTokenVault>();
            Assert.Equal(accessToken, await vault.GetValidTokenAsync(CancellationToken.None));
        }
    }

    private static ServiceProvider CreatePaperProvider(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:TradingDatabase"] = connectionString,
                ["Trading:Mode"] = "Paper",
                ["IdentityBootstrap:Enabled"] = "false"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTradingSystemInfrastructure(configuration);
        // These database-only tests deliberately omit the optional archive. A real
        // web host supplies its configuration/environment; this fixture does not.
        foreach (var descriptor in services.Where(d => d.ServiceType.FullName ==
            "TradingSystem.Infrastructure.MarketData.HistoricalQuoteArchive").ToArray())
            services.Remove(descriptor);
        return services.BuildServiceProvider();
    }
}

public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("RUN_POSTGRES_TESTS"),
                "true",
                StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Set RUN_POSTGRES_TESTS=true on a host with Docker to run.";
        }
    }
}
