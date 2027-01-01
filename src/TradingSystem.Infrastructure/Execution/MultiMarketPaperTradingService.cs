using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class MultiMarketPaperTradingService(
    IServiceScopeFactory scopeFactory,
    IGrowwReadOnlyGateway gateway,
    IOptions<AutomatedPaperTradingOptions> options,
    IOptions<MarketDataOptions> marketOptions,
    TimeProvider timeProvider,
    LiveExecutionWakeSignal liveWakeSignal,
    TradingEngineEvidenceRecorder evidenceRecorder,
    ILogger<MultiMarketPaperTradingService> logger, ProtectionQuoteCache? protectionQuotes = null,
    NiftyDecisionFeed? decisionFeed = null) : BackgroundService
{
    private static readonly TimeZoneInfo IndiaTimeZone = FindIndiaTimeZone();
    private readonly ConcurrentDictionary<string, DateTimeOffset> lastEvaluated = new(StringComparer.OrdinalIgnoreCase);
    private readonly CandleClaimRecovery sensexCandleRecovery = new();
    private readonly EntryReadDeadline sensexReads = new(scopeFactory);
    private DateTimeOffset? lastStaleSensexCandle;
    // One serial retry ticket, not a new entry worker. A futures commit can
    // arrive before, during or after the initial price-only calculation.
    private sealed record PartialChartScan(string Source, Guid IndexId, Guid FutureId,
        DateTimeOffset Close, StrategyPriceBar Bar)
    {
        // A commit notification accelerates the read, but is not the source
        // of truth. Bound the backup checks on the existing serial cadence.
        public DateTimeOffset NextProbe { get; set; } = Close.AddSeconds(2);
        private string? notifiedSource;
        private bool standbyChecked;
        public bool Notified => notifiedSource != null;
        public bool Due(DateTimeOffset now, NiftyDecisionFeed? feed, string active)
        {
            if (NiftyClosedMinuteRefresh.CloseAt(now) != Close) return false;
            // A switch after the price-only scan must not strand the other
            // routes. Only a committed minute on the new provider can wake it.
            var committed = feed?.HasSensexFuture(active, FutureId, Close) == true;
            if (active != Source && !committed) return false;
            if (!committed && !standbyChecked && feed?.Standby(true, active, Close, FutureId) != null)
            {
                standbyChecked = true;
                return true;
            }
            var wake = notifiedSource != active && committed;
            if (!wake && now < NextProbe) return false;
            if (wake) notifiedSource = active;
            NextProbe = now.AddSeconds(now < Close.AddSeconds(5) ? 4 : 10);
            return true;
        }
    }
    private PartialChartScan? partialScan;
    private readonly ConcurrentDictionary<Guid, decimal> favourablePriceByPosition = new();
    private readonly ConcurrentDictionary<string, bool> degradedManagement = new();
    private readonly ConcurrentDictionary<string, EngineCycleTiming> entryTimings = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            foreach (var market in new[] { TradingMarketCatalog.Sensex })
                await evidenceRecorder.RecordAsync(market.Code, "regular", "Startup", "Disabled",
                    "Automated trading is disabled by server configuration.", timeProvider.GetUtcNow(),
                    new { options.Value.Enabled }, stoppingToken);
            return;
        }
        await Task.WhenAll(RunEntryLoopAsync(stoppingToken), RunPositionLoopAsync(stoppingToken),
            RunPostExitResearchLoopAsync(stoppingToken));
    }

    private async Task RunPostExitResearchLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            foreach (var market in new[] { TradingMarketCatalog.Sensex })
            {
                try
                {
                    var local = TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), IndiaTimeZone);
                    if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                        TimeOnly.FromDateTime(local.DateTime) < market.SessionStart ||
                        TimeOnly.FromDateTime(local.DateTime) > market.SessionEnd) continue;
                    await using var scope = scopeFactory.CreateAsyncScope();
                    await CaptureExitResearchAsync(scope.ServiceProvider.GetRequiredService<TradingDbContext>(),
                        market, timeProvider.GetUtcNow(), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception exception)
                {
                    await evidenceRecorder.RecordAsync(market.Code, "post-exit", "Research", "Faulted",
                        "Post-exit observation failed; trading loops remain independent.", timeProvider.GetUtcNow(),
                        TradingEngineEvidenceRecorder.FailureEvidence(exception), token);
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(30), token);
        }
    }

    private Task RunEntryLoopAsync(CancellationToken stoppingToken)
    {
        var markets = options.Value.NaturalGasEnabled
            ? new[] { TradingMarketCatalog.Sensex,
                TradingMarketCatalog.NaturalGas }
            : [TradingMarketCatalog.Sensex];
        // Separate scopes and one awaited lane per market. Strategy admission,
        // selected lots, duplicate checks and live risk enforcement stay intact.
        return Task.WhenAll(markets.Select(market => RunMarketEntryLoopAsync(market, stoppingToken)));
    }

    private Task RunMarketEntryLoopAsync(TradingMarketDefinition market, CancellationToken stoppingToken)
    {
        DateTimeOffset? lastSlowLog = null;
        return MarketEvaluationCadence.RunAsync(timeProvider,
            TimeSpan.FromSeconds(options.Value.EvaluationIntervalSeconds), async token =>
        {
            var timer = Stopwatch.StartNew();
            var timing = entryTimings.GetOrAdd(market.Code, static _ => new EngineCycleTiming(TimeProvider.System));
            timing.Start("PositionManagement");
            try
            {
                if (degradedManagement.ContainsKey(market.Code))
                {
                    await evidenceRecorder.RecordAsync(market.Code, "regular", "PositionManagement",
                        "ProtectionDegraded", "New entries paused until existing position management recovers.",
                        timeProvider.GetUtcNow(), new { market.Code }, token);
                    return;
                }
                await RunMarketAsync(market, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (EntryReadDeadline.Unavailable failure)
            {
                await evidenceRecorder.RecordAsync(market.Code, "regular", timing.Current, "DataStale",
                    failure.Message, timeProvider.GetUtcNow(), new { stage = timing.Current }, token);
            }
            catch (Exception exception)
            {
                LogCycleFailed(logger, market.Code, exception);
                await evidenceRecorder.RecordAsync(market.Code, "regular",
                    timing.Current, "Faulted",
                    "Entry evaluation failed before completion.", timeProvider.GetUtcNow(),
                    TradingEngineEvidenceRecorder.FailureEvidence(exception), token);
            }
            finally
            {
                var now = timeProvider.GetUtcNow();
                var work = timer.Elapsed - timing.ScheduledWait;
                if (work >= TimeSpan.FromSeconds(5) &&
                    (lastSlowLog is null || now - lastSlowLog >= TimeSpan.FromSeconds(20)))
                {
                    lastSlowLog = now;
                    var slowest = timing.Slowest;
                    var elapsedMs = (long)work.TotalMilliseconds;
                    LogSlowEntryCycle(logger, market.Code, slowest.Name, elapsedMs);
                    evidenceRecorder.RecordSlowCycle(market.Code, slowest.Name, elapsedMs, now,
                        (long)slowest.Elapsed.TotalMilliseconds);
                }
            }
        }, stoppingToken, market == TradingMarketCatalog.Sensex && decisionFeed != null
            ? decisionFeed.WaitSensexAsync : null);
    }

    // Position protection must not wait for candle research or entry decisions to finish.
    private Task RunPositionLoopAsync(CancellationToken stoppingToken)
    {
        var markets = options.Value.NaturalGasEnabled
            ? new[] { TradingMarketCatalog.Sensex,
                TradingMarketCatalog.NaturalGas }
            : [TradingMarketCatalog.Sensex];
        return Task.WhenAll(markets.Select(market => RunMarketPositionLoopAsync(market, stoppingToken)));
    }

    private async Task RunMarketPositionLoopAsync(TradingMarketDefinition market, CancellationToken stoppingToken)
    {
        using var cadence = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.EvaluationIntervalSeconds), timeProvider);
        while (!stoppingToken.IsCancellationRequested)
        {
            {
                try { await RunPositionCycleAsync(market, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception)
                {
                    degradedManagement[market.Code] = true;
                    LogCycleFailed(logger, market.Code, exception);
                    await evidenceRecorder.RecordAsync(market.Code, "positions", "PositionManagement",
                        "Faulted", "Position monitoring failed.", timeProvider.GetUtcNow(),
                        TradingEngineEvidenceRecorder.FailureEvidence(exception), stoppingToken);
                }
            }
            if (!await cadence.WaitForNextTickAsync(stoppingToken)) return;
        }
    }

    private async Task RunPositionCycleAsync(TradingMarketDefinition market, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var india = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        if (india.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return;
        var localTime = TimeOnly.FromDateTime(india.DateTime);
        if (localTime < market.SessionStart || localTime > market.SessionEnd) return;
        Guid[] ids;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            ids = await db.MarketPaperPositions.AsNoTracking().Where(value => value.Market == market.Code &&
                value.Status == "Active" && !value.Strategy.StartsWith("Hero Zero|") &&
                !value.Strategy.StartsWith(IntradayExpansionPairService.StrategyPrefix))
                .Select(value => value.Id).ToArrayAsync(cancellationToken);
        }
        var healthy = true;
        foreach (var id in ids)
            healthy &= await PositionManagementRecovery.RunAsync(async protectionOnly =>
            {
                // Never retry stale tracked entities: reload the position, obtain a fresh
                // quote and recompute against the latest committed stop/remaining units.
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                await ManagePositionsAsync(db, market, id, protectionOnly, deadline.Token);
            }, async (exception, stage) =>
            {
                LogCycleFailed(logger, market.Code, exception);
                degradedManagement[market.Code] = true;
                await evidenceRecorder.RecordAsync(market.Code, "positions", stage,
                    "Faulted", "Position management degraded; protective recovery attempted.",
                    timeProvider.GetUtcNow(), new { positionId = id,
                        failure = TradingEngineEvidenceRecorder.FailureEvidence(exception) }, cancellationToken);
            }, cancellationToken);
        if (healthy) degradedManagement.TryRemove(market.Code, out _);
    }

    private sealed record SensexRecheck(RecoveryWatch? Watch, SensexContinuationFeed.Fill? Fill);

    internal Task RunMarketAsync(TradingMarketDefinition market, CancellationToken cancellationToken)
    {
        var handoff = new EntryFeedRecheck<SensexRecheck>(timeProvider);
        return handoff.RunAsync(() => EvaluateMarketAsync(market, handoff, cancellationToken));
    }

    private async Task EvaluateMarketAsync(TradingMarketDefinition market, EntryFeedRecheck<SensexRecheck> handoff,
        CancellationToken cancellationToken, PartialChartScan? only = null)
    {
        entryTimings.GetOrAdd(market.Code, static _ => new EngineCycleTiming(TimeProvider.System))
            .Enter("ConfigurationAndInstrument");
        // This is the entry-only loop. Position protection and retries on a
        // missing quote/future still run on their original cadence.
        var retryCharts = market == TradingMarketCatalog.Sensex && handoff.Retry == null &&
            marketOptions.Value.CandleIntervalSeconds == 60 && partialScan is { } ticket &&
            lastEvaluated.GetValueOrDefault(market.Code) == ticket.Close.AddMinutes(-1) &&
            ticket.Due(timeProvider.GetUtcNow(), decisionFeed, PaperDataSource.Of(gateway, market.Code))
            ? ticket : null;
        if (only != null && (retryCharts != only || degradedManagement.ContainsKey(market.Code))) return;
        var retryComparison = market == TradingMarketCatalog.Sensex && retryCharts == null &&
            handoff.Retry == null && marketOptions.Value.CandleIntervalSeconds == 60 &&
            comparisonRetry is { } deferred && lastEvaluated.GetValueOrDefault(market.Code) == deferred.Close.AddMinutes(-1) &&
            deferred.Ready(NiftyClosedMinuteRefresh.CloseAt(timeProvider.GetUtcNow()), recoveryEngine)
            ? deferred : null;
        if (retryComparison == null && retryCharts == null && market.InstrumentType == InstrumentType.Index &&
            lastEvaluated.TryGetValue(market.Code, out var evaluated) &&
            MarketEvaluationCadence.AwaitNextClose(evaluated,
                marketOptions.Value.CandleIntervalSeconds, timeProvider.GetUtcNow()))
            return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var sensexInputs = market == TradingMarketCatalog.Sensex;
        Task<T> InputAsync<T>(string input, Func<TradingDbContext, CancellationToken, Task<T>> read) =>
            sensexInputs ? sensexReads.ReadAsync(input, read, cancellationToken) : read(db, cancellationToken);
        var lotConfiguration = sensexInputs
            ? await sensexReads.FromScopeAsync("Sensex lot configuration",
                (services, ct) => services.GetRequiredService<ITradingLotConfigurationService>().GetAsync(ct),
                cancellationToken)
            : await scope.ServiceProvider.GetRequiredService<ITradingLotConfigurationService>().GetAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var india = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        if (india.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return;
        var localTime = TimeOnly.FromDateTime(india.DateTime);
        if (localTime < market.SessionStart || localTime > market.SessionEnd) return;
        if (sensexInputs && await InputAsync("Sensex kill switch", EfPaperKillSwitchService.ActiveAsync))
        {
            comparisonRetry = null;
            recoveryEngine?.Cancel();
            confirmedContract = null;
            return;
        }
        var today = DateOnly.FromDateTime(india.Date);
        var underlying = await InputAsync("Sensex underlying",
            (input, ct) => FindUnderlyingAsync(input, market, today, ct));
        if (underlying is null)
        {
            await evidenceRecorder.RecordAsync(market.Code, "regular", "Instrument", "InstrumentUnavailable",
                "The index instrument is not synchronised.", now,
                new { market.UnderlyingSymbol, market.Exchange }, cancellationToken);
            return;
        }

        // Position management runs independently; never open index trades at/after 15:00 IST.
        if (market == TradingMarketCatalog.Sensex &&
            !IndexEntryWindowPolicy.AllowsEntry(localTime,
                TimeOnly.ParseExact(options.Value.EntryWindowStart, "HH:mm"),
                TimeOnly.ParseExact(options.Value.EntryCutoff, "HH:mm")))
        {
            await evidenceRecorder.RecordAsync(market.Code, "regular", "EntryWindow", "OutsideEntryWindow",
                "New entries are outside the configured entry window.", now,
                new { localTime, options.Value.EntryWindowStart, options.Value.EntryCutoff }, cancellationToken);
            return;
        }

        entryTimings[market.Code].Enter("CompletedCandles");
        var interval = marketOptions.Value.CandleIntervalSeconds;
        var sessionStartUtc = new DateTimeOffset(india.Date, india.Offset).ToUniversalTime();
        // One evaluation must use a coherent provider, even if recovery switches
        // the preferred source between the index and futures database reads.
        var candleSource = PaperDataSource.Of(gateway, market.Code);
        var close = NiftyClosedMinuteRefresh.CloseAt(now);
        if (only == null && retryCharts != null && retryCharts.Close == close && decisionFeed != null &&
            decisionFeed.Standby(true, candleSource, close, retryCharts.FutureId) != null &&
            !await InputAsync("Sensex open positions", (input, ct) => input.MarketPaperPositions.AsNoTracking()
                .AnyAsync(p => p.Market == market.Code && p.Status == "Active", ct)) &&
            !await InputAsync("Sensex execution state", (input, ct) => input.LiveExecutionIntents.AsNoTracking()
                .AnyAsync(p => (p.Market == "sensex" || p.Market == "SENSEX") &&
                    (p.Status != "Closed" && p.Status != "Rejected" || p.ExternalReconciliationPending), ct)) &&
            await decisionFeed.HandoffAsync(true, candleSource, close, cancellationToken, retryCharts.FutureId))
        {
            candleSource = PaperDataSource.Of(gateway, market.Code);
            now = timeProvider.GetUtcNow();
        }
        if (market == TradingMarketCatalog.Sensex && interval == 60 && handoff.Retry == null &&
            !lastEvaluated.ContainsKey(market.Code) && recoverySession == null &&
            await InputAsync("Sensex last decision", (input, ct) => CompletedEntryMinute.NoSignal(
                input.MarketStrategyAudits, market.Code, underlying.Id, close.AddMinutes(-1)).AnyAsync(ct)))
        {
            lastEvaluated[market.Code] = close.AddMinutes(-1);
            return;
        }
        if (market == TradingMarketCatalog.Sensex && interval == 60 && decisionFeed != null &&
            lastEvaluated.GetValueOrDefault(market.Code) != close.AddMinutes(-1) &&
            decisionFeed.Standby(true, candleSource, close) != null &&
            !await InputAsync("Sensex open positions", (input, ct) => input.MarketPaperPositions.AsNoTracking()
                .AnyAsync(p => p.Market == market.Code && p.Status == "Active", ct)) &&
            await decisionFeed.HandoffAsync(true, candleSource, close, cancellationToken))
        {
            candleSource = PaperDataSource.Of(gateway, market.Code);
            now = timeProvider.GetUtcNow();
        }
        var candles = await InputAsync("Sensex cash candles", (input, ct) =>
            input.Candles.AsNoTracking().Where(value => value.InstrumentId == underlying.Id &&
                value.IntervalSeconds == interval && value.Source == candleSource &&
                (market.Code != "sensex" || value.OpenTimeUtc <= now.AddSeconds(-interval)) &&
                (market.InstrumentType != InstrumentType.Index || value.OpenTimeUtc >= sessionStartUtc))
            .OrderByDescending(value => value.OpenTimeUtc).Take(market.InstrumentType == InstrumentType.Index ? 600 : 90)
            .OrderBy(value => value.OpenTimeUtc).ToListAsync(ct));
        var streamGeneration = market == TradingMarketCatalog.Sensex && interval == 60
            ? decisionFeed?.For(candleSource).CompleteSensex(underlying.Id, candles, NiftyClosedMinuteRefresh.CloseAt(now)) : null;
        if (candles.Count < (market.InstrumentType == InstrumentType.Index ? 12 : 21))
        {
            await evidenceRecorder.RecordAsync(market.Code, "regular", "CompletedCandles", "WarmingUp",
                "Insufficient completed candles for evaluation.", now,
                new { count = candles.Count, minimum = market.InstrumentType == InstrumentType.Index ? 12 : 21,
                    interval }, cancellationToken);
            return;
        }
        if (market == TradingMarketCatalog.Sensex && interval == 60 &&
            closeRecovery.Due(now, candles[^1].OpenTimeUtc, candleSource))
        {
            entryTimings[market.Code].Enter("SensexClosedMinuteRepair");
            var recovered = await RecoverSensexCloseAsync(db, underlying, candleSource, now, cancellationToken);
            now = timeProvider.GetUtcNow();
            if (PaperDataSource.Of(gateway, market.Code) != candleSource ||
                NiftyClosedMinuteRefresh.CloseAt(now) != candles[^1].OpenTimeUtc.AddMinutes(2)) return;
            if (recovered is not null) candles.Add(recovered);
        }
        var latest = candles[^1];
        if (!handoff.Accepts(latest.OpenTimeUtc.AddSeconds(interval))) return;
        if (retryComparison != null && (!retryComparison.Ready(latest.OpenTimeUtc.AddMinutes(1), recoveryEngine) ||
            retryComparison.Cash != candleSource || retryComparison.Peer != PaperDataSource.Of(gateway, "nifty")))
        {
            comparisonRetry = null;
            return;
        }
        if (retryComparison == null && retryCharts == null && lastEvaluated.GetValueOrDefault(market.Code) == latest.OpenTimeUtc)
        {
            await evidenceRecorder.RecordAsync(market.Code, "regular", "CompletedCandles", "WaitingForNextCandle",
                "This completed candle was already evaluated.", now,
                new { latest.OpenTimeUtc, interval, count = candles.Count }, cancellationToken);
            return;
        }
        var priceBars = candles.Select(x =>
            new StrategyPriceBar(x.OpenTimeUtc, x.Open, x.High, x.Low, x.Close)).ToArray();
        SensexFutureConfirmation? preparedConfirmation = null;
        Guid? sensexFutureId = null;
        if (market == TradingMarketCatalog.Sensex)
        {
            entryTimings[market.Code].Enter("SensexLevelContext");
            var future = await InputAsync("Sensex futures contract",
                (input, ct) => IndexCloseReads.FrontAsync(input, market, today, ct));
            sensexFutureId = future?.Id;
            // A persisted provider minute can refine the streamed high/low or
            // close. Recompute from the entire freshly read series; never splice
            // or carry over a setup from the provisional price-only pass.
            if (retryCharts != null && (PaperDataSource.Of(gateway, market.Code) != candleSource ||
                retryCharts.Source != candleSource &&
                    decisionFeed?.HasSensexFuture(candleSource, retryCharts.FutureId, close) != true ||
                retryCharts.IndexId != underlying.Id || retryCharts.FutureId != sensexFutureId ||
                retryCharts.Close != close || retryCharts.Bar.OpenTimeUtc != latest.OpenTimeUtc ||
                !latest.IsValid || latest.OpenTimeUtc.AddSeconds(interval) != close)) return;
            var futureCandles = future is null ? [] : await InputAsync("Sensex futures candles",
                (input, ct) => IndexCloseReads.SensexFutureAsync(input, future.Id, candleSource,
                    interval, sessionStartUtc, latest.OpenTimeUtc, ct));
            preparedConfirmation = SensexFutureConfirmationPolicy.Evaluate(priceBars,
                futureCandles.Select(value => new SensexFutureVolumeBar(value.OpenTimeUtc, value.Volume)).ToArray(), interval);
            if (retryCharts != null && (PaperDataSource.Of(gateway, market.Code) != candleSource ||
                !preparedConfirmation.Ready ||
                preparedConfirmation.LatestFutureAtUtc != latest.OpenTimeUtc))
            {
                return;
            }
            if (!SensexFutureConfirmationPolicy.IsCurrentDecisionCandle(latest.OpenTimeUtc, interval, timeProvider.GetUtcNow()))
            {
                if (lastStaleSensexCandle != latest.OpenTimeUtc)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "DataIncomplete", 0m,
                        [$"StaleIndexCandle: {candleSource} Sensex candle is outside its decision window."], cancellationToken);
                    lastStaleSensexCandle = latest.OpenTimeUtc;
                }
                return;
            }
        }
        entryTimings[market.Code].Enter("EvidencePersistence");
        var evaluation = timeProvider.GetUtcNow();
        await using var evidence = new SelectionEvidence(market == TradingMarketCatalog.Sensex && interval == 60);
        var closedDetails = new { latest.OpenTimeUtc, latest.Close, interval, count = candles.Count,
                closeToEvaluationMs = (long)(evaluation - latest.OpenTimeUtc.AddSeconds(interval)).TotalMilliseconds,
                streamMinute = streamGeneration.HasValue, source = candleSource,
                lots = lotConfiguration.ForMarket(market.Code) };
        await evidence.WriteAsync(() => evidenceRecorder.RecordAsync(market.Code, "regular", "CompletedCandles",
            "Evaluating", $"Evaluating completed candle {closedDetails.OpenTimeUtc:O}.", evaluation,
            closedDetails, cancellationToken));
        // Read the decision's prior entries before claiming the minute. A blocked
        // connection must not consume the candle or the confirmation retry.
        (string Strategy, DateTimeOffset Entry)[] chartHistory = [];
        if (sensexInputs && interval == 60 && retryComparison == null)
        {
            entryTimings[market.Code].Enter("ChartEntryHistory");
            var previousEntries = await InputAsync("Sensex prior entries",
                (input, ct) => input.MarketPaperPositions.AsNoTracking()
                    .Where(p => p.Market == market.Code && p.OpenedAtUtc >= sessionStartUtc)
                    .Select(p => new { p.Strategy, p.OpenedAtUtc }).ToArrayAsync(ct));
            if (!SensexFutureConfirmationPolicy.IsCurrentDecisionCandle(latest.OpenTimeUtc, interval,
                    timeProvider.GetUtcNow())) return;
            chartHistory = previousEntries.Select(p => (p.Strategy, p.OpenedAtUtc)).ToArray();
        }
        var hadClaim = lastEvaluated.TryGetValue(market.Code, out var previousClaim);
        if (sensexInputs && retryCharts == null)
            comparisonRetry = null;
        lastEvaluated[market.Code] = latest.OpenTimeUtc;
        if (market == TradingMarketCatalog.Sensex && handoff.Retry == null && retryCharts == null && retryComparison == null)
        {
            var savedSession = recoverySession;
            var savedContract = confirmedContract;
            var savedEngine = recoveryEngine?.CopyConfirmation() ?? recoveryEngine?.CopyBeforeSignal();
            handoff.Claim(() =>
            {
                if (lastEvaluated.GetValueOrDefault(market.Code) != latest.OpenTimeUtc ||
                    !sensexCandleRecovery.TryRelease(latest.OpenTimeUtc.AddSeconds(interval), timeProvider.GetUtcNow())) return;
                recoverySession = savedSession;
                confirmedContract = savedContract;
                recoveryEngine = savedEngine;
                if (hadClaim) lastEvaluated[market.Code] = previousClaim;
                else lastEvaluated.TryRemove(market.Code, out _);
            });
        }
        entryTimings[market.Code].Enter("StrategyAndConfirmation");

        var lifecycle = market == TradingMarketCatalog.Sensex
            ? SensexSetupLifecyclePolicy.Evaluate(priceBars)
            : null;
        if (lifecycle is not null && retryCharts == null && retryComparison == null)
        {
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code, underlying.Id,
                latest.OpenTimeUtc, "SensexSetupLifecycle", .50m,
                JsonSerializer.Serialize(lifecycle)));
            await db.SaveChangesAsync(cancellationToken);
        }
        var decision = market == TradingMarketCatalog.NaturalGas
            ? EvaluateNaturalGas(candles)
            : market == TradingMarketCatalog.Sensex
                ? new MarketDecision(null, 0m, SensexLevelEntryPolicy.Scan, [])
                : Evaluate(candles);
        MarketStateAssessmentV2? marketStateV2 = null;
        DecisionFeatureSnapshotV2? decisionSnapshotV2 = null;
        var sensexReference = 0m;
        var sensexRelativeVolume = 0m;
        if (market == TradingMarketCatalog.Sensex)
        {
            var closes = candles.Select(value => value.Close).ToArray();
            var fastV2 = TechnicalIndicators.ExponentialMovingAverage(closes, 9);
            var slowV2 = TechnicalIndicators.ExponentialMovingAverage(closes,
                Math.Min(21, closes.Length));
            var confirmation = preparedConfirmation!;
            var (reference, stateV2, vwapV2, relativeVolume) =
                SensexLevelEntryPolicy.Context(priceBars, confirmation, fastV2, slowV2);
            sensexReference = reference;
            sensexRelativeVolume = relativeVolume;
            marketStateV2 = stateV2;
            var openingV2 = candles.Take(Math.Min(3, candles.Count)).ToArray();
            // The separate VWAP study must never see an index mean as VWAP.
            if (vwapV2 > 0m && retryComparison == null)
                scope.ServiceProvider.GetService<DirectionalObservationWriter>()?.Enqueue(market.Code, underlying.Id,
                    latest.OpenTimeUtc, priceBars, confirmation.Vwap,
                    openingV2.Max(value => value.High), openingV2.Min(value => value.Low));
            var multiTimeframeV2 = MultiTimeframeDecisionPolicy.Analyze(priceBars,
                decision.Direction, openingV2.Max(value => value.High),
                openingV2.Min(value => value.Low));
            var researchAtrV2 = AverageTrueRange(candles.TakeLast(15).ToArray());
            decimal? researchStopV2 = decision.Direction == Direction.Buy
                ? latest.Close - researchAtrV2
                : decision.Direction == Direction.Sell ? latest.Close + researchAtrV2 : null;
            decimal? researchTargetV2 = decision.Direction == Direction.Buy
                ? latest.Close + researchAtrV2
                : decision.Direction == Direction.Sell ? latest.Close - researchAtrV2 : null;
            var snapshotV2 = new DecisionFeatureSnapshotV2("decision-dataset-v2", market.Code,
                latest.OpenTimeUtc, latest.Close, decision.Strategy, decision.Direction,
                decision.Confidence, stateV2, lifecycle?.Phase.ToString() ?? "Scanning",
                vwapV2, fastV2, slowV2,
                latest.Close <= 0m ? 0m : researchAtrV2 /
                    latest.Close * 100m,
                sensexRelativeVolume, openingV2.Max(value => value.High),
                openingV2.Min(value => value.Low), researchStopV2, researchTargetV2,
                [.. decision.Reasons, .. multiTimeframeV2.Evidence], []);
            decisionSnapshotV2 = snapshotV2;
        }
        Candle[] opportunityPrevious = [];
        var initialDecision = decision;
        var initialSnapshot = decisionSnapshotV2;
        if (market == TradingMarketCatalog.Sensex)
        {
            RecoveryWatch? recovery = null;
            IReadOnlyList<SensexEntrySelection> independent = [];
            IndexSessionRead? sessionRead = null;
            async Task<Candle[]> PreviousSessionsAsync()
            {
                var candidates=await db.Candles.AsNoTracking().Where(c=>c.InstrumentId==underlying.Id &&
                        c.IntervalSeconds==interval && c.Source==candleSource && c.OpenTimeUtc<sessionStartUtc)
                    .OrderByDescending(c=>c.OpenTimeUtc).Take(2500).ToArrayAsync(cancellationToken);
                return candidates.GroupBy(c=>DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(c.OpenTimeUtc,IndiaTimeZone).Date))
                    .OrderByDescending(g=>g.Key).Take(5).SelectMany(g=>g).OrderBy(c=>c.OpenTimeUtc).ToArray();
            }
            SensexEntrySelection selection;
            if (interval == 60)
            {
                string[] scannedCharts = [];
                var charts = retryComparison == null && handoff.Retry?.Watch == null
                    ? IndexChartStrategies.ForSensex(scope.ServiceProvider.GetRequiredService<ITradingStrategy>(),
                        underlying.Id, decisionSnapshotV2!, priceBars,
                        scope.ServiceProvider.GetRequiredService<IOptions<PriceActionStrategyOptions>>().Value,
                        chartHistory, out scannedCharts, out sessionRead)
                    : [];
                var waitingForInputs = false;
                if (retryComparison == null && handoff.Retry?.Watch == null && priceBars.Length >= 16)
                {
                    var incomplete = decisionSnapshotV2!.Vwap <= 0m;
                    if (incomplete && sensexFutureId is { } id)
                        partialScan = new(candleSource, underlying.Id, id, close, priceBars[^1]);
                    if (incomplete || scannedCharts.Length < IndexChartStrategies.SensexChartCount || partialScan?.Close == close)
                    {
                        var status = incomplete ? "ChartFuturesPending" :
                            scannedCharts.Length < IndexChartStrategies.SensexChartCount ? "ChartInputsIncomplete" : "ChartFuturesRecovered";
                        await evidence.WriteAsync(() => evidenceRecorder.RecordAsync(market.Code, "regular",
                            "ChartScan", status, $"Sensex {close:O}: {scannedCharts.Length}/{IndexChartStrategies.SensexChartCount} chart strategies scanned.",
                            timeProvider.GetUtcNow(), new { close, candleSource, sensexFutureId, scannedCharts,
                                cashBar = priceBars[^1], previousCashBar = retryCharts?.Bar,
                                cashChanged = retryCharts != null && retryCharts.Bar != priceBars[^1],
                                notified = retryCharts?.Notified, originalSource = retryCharts?.Source,
                                streamMinute = streamGeneration.HasValue,
                                preparedConfirmation!.Status, preparedConfirmation.LatestFutureAtUtc }, cancellationToken));
                    }
                    if (!incomplete && retryCharts == null) partialScan = null;
                }
                if (retryCharts != null)
                {
                    // Only qualify the newly available routes. Don't reset a dip
                    // watch or submit another price-only setup from this candle.
                    selection = new(new(null, 0m, SensexLevelEntryPolicy.Scan,
                        ["Futures arrived after the index close."]), false, false, null, null);
                }
                else
                {
                    (selection, recovery) = await SelectRecoveryAsync(scope.ServiceProvider, priceBars, today,
                        latest.Source, marketStateV2!.Confidence, cancellationToken, streamGeneration,
                        handoff.Retry?.Watch?.BeforeSignal, handoff.Retry?.Watch == null,
                        charts.Count == 0 && handoff.Retry == null && partialScan?.Close == close
                            ? JoinPendingChartsAsync : null, retryComparison);
                    if (retryComparison != null && (inputTiming?.RouteChanged == true ||
                        inputTiming?.WaitingForInputs == true)) return;
                    if (inputTiming?.RouteChanged == true && handoff.Request(close, new(null, null)))
                    {
                        lastEvaluated.TryRemove(market.Code, out _);
                        return;
                    }
                    waitingForInputs = inputTiming?.WaitingForInputs == true && handoff.Retry?.Watch == null &&
                        timeProvider.GetUtcNow() < close.AddMinutes(1);
                    if (waitingForInputs)
                        lastEvaluated.TryRemove(market.Code, out _);
                    if (handoff.Retry?.Watch?.BeforeSignal != null)
                        recovery = recovery?.Early;
                    if (handoff.Retry?.Watch is { } previous && (recovery == null ||
                        !ReferenceEquals(previous.OriginalBinding, recovery.OriginalBinding) ||
                        previous.OriginalPlan != recovery.OriginalPlan ||
                        !ReferenceEquals(previous.Binding, recovery.Binding) ||
                        previous.Panel.Generation != recovery.Panel.Generation || previous.Plan != recovery.Plan))
                    {
                        if (previous.BeforeSignal == null) recoveryEngine?.Cancel();
                        await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "RecoveryExpired",
                            decision.Confidence, ["The new feed did not validate the same contract and entry plan."], cancellationToken);
                        return;
                    }
                    var selectedAt = timeProvider.GetUtcNow();
                    var selectedReason = $"Selection for {latest.OpenTimeUtc:O}: {(selection.Candidate.Reasons.Count > 0 ? selection.Candidate.Reasons[0] : null)}";
                    var selectedDetails = new { latest.OpenTimeUtc, closeToSignalMs = (long)(selectedAt - latest.OpenTimeUtc.AddMinutes(1)).TotalMilliseconds,
                            recoveredComparisons = retryComparison?.Keys,
                            streamMinute = streamGeneration.HasValue, source = candleSource, scannedCharts, sessionRead, streamReference, inputTiming,
                            feedRecheck = handoff.Retry != null };
                    await evidence.WriteAsync(() => evidenceRecorder.RecordAsync(market.Code, "regular",
                        retryComparison == null ? "SensexSelection" : "SensexComparisonRecovery",
                        waitingForInputs ? "AwaitingInputs" : "SelectionCompleted",
                        selectedReason, selectedAt, selectedDetails, cancellationToken));
                }
                // A chart-only pass can have finished while the original
                // continuation was observing prices. Never replace its radar
                // with the earlier price-only snapshot.
                var completedDuringWait = retryCharts == null && scannedCharts.Length < IndexChartStrategies.SensexChartCount &&
                    decisionSnapshotV2!.Vwap <= 0m && sensexFutureId != null && partialScan == null;
                if (waitingForInputs && charts.Count == 0)
                {
                    if (!completedDuringWait)
                        scope.ServiceProvider.GetService<StrategyRadar>()?.Record(market.Code, close, scannedCharts, charts, [], sessionRead);
                    return;
                }
                var eligibleCharts = retryCharts == null ? charts :
                    charts.Where(s => !IndexChartStrategies.PriceOnly(s.StrategyId)).ToArray();
                if (selection.Candidate.Direction != null || eligibleCharts.Count > 0)
                    opportunityPrevious = await PreviousSessionsAsync();
                if (eligibleCharts.Count > 0)
                {
                    var previousBars = opportunityPrevious.Select(c =>
                        new StrategyPriceBar(c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close)).ToArray();
                    independent = IndexChartStrategies.QualifySensex(eligibleCharts, priceBars, timeProvider.GetUtcNow(),
                        s => SensexEntryOpportunityReadiness.Assess(s, priceBars, previousBars,
                            lifecycle!, sensexReference, interval, now));
                }
                if (retryComparison != null && recovery == null) return;
                if (retryComparison == null && !completedDuringWait && handoff.Retry?.Watch == null)
                    scope.ServiceProvider.GetService<StrategyRadar>()?.Record(market.Code, latest.OpenTimeUtc.AddMinutes(1),
                        scannedCharts, charts, independent.Where(x => x.Candidate.Direction.HasValue && x.Opportunity != null)
                            .Select(x => (x.Candidate.Strategy, x.Candidate.Direction!.Value, x.Opportunity!.ExpiresAtUtc)), sessionRead);
                if (waitingForInputs && independent.Count == 0) return;
                if (retryCharts != null)
                {
                    partialScan = null;
                    if (independent.Count == 0) return;
                }
            }
            else
            {
                opportunityPrevious = await PreviousSessionsAsync();
                var previousBars=opportunityPrevious.Select(c=>new StrategyPriceBar(c.OpenTimeUtc,c.Open,c.High,c.Low,c.Close)).ToArray();
                selection = SensexLevelEntryPolicy.Select(priceBars, interval, false,
                    marketStateV2!.Confidence, s => SensexEntryOpportunityReadiness.Assess(
                        s, priceBars, previousBars, lifecycle!, sensexReference, interval, now));
            }
            handoff.Decided();
            // Never let a minute-long confirmation watch consume the window
            // for a separate, already qualified entry. No parallel EF writes.
            foreach (var item in independent.OrderByDescending(x => x.Candidate.Confidence)
                         .ThenByDescending(x => x.Candidate.Direction is { } side ? sessionRead?.Priority(side) ?? 0 : 0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (handoff.Pending || PaperDataSource.Of(gateway, market.Code) != latest.Source) return;
                if (item.Opportunity is { } intent && timeProvider.GetUtcNow() < intent.ExpiresAtUtc)
                    await ProcessEntryAsync(item, null);
            }
            if (retryCharts == null && (selection.Candidate.Direction != null || independent.Count == 0))
                await ProcessEntryAsync(selection, recovery);
        }
        else await ProcessEntryAsync(null, null);

        async Task JoinWatchAsync(Task watch, Task premium)
        {
            var both = Task.WhenAll(watch, premium);
            await JoinPendingChartsAsync(watch);
            await both;
        }

        async Task JoinPendingChartsAsync(Task watch)
        {
            // The watch reads quotes only. While it is waiting the same serial
            // lane can finish the seven outstanding routes in a fresh scope.
            // A chart-only attempt cannot start or replace a dip watch. Both
            // admissions re-check the actual position before committing.
            if (retryCharts == null && decisionFeed != null && partialScan is { } pending &&
                pending.Close == close && pending.Source == latest.Source && !watch.IsCompleted)
            {
                var arrived = decisionFeed.SensexFutureCommit(pending.Source, pending.FutureId, close);
                if (await Task.WhenAny(watch, arrived) == arrived && await arrived && !watch.IsCompleted)
                {
                    try
                    {
                        await EvaluateMarketAsync(market, new(timeProvider), cancellationToken, pending);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        await evidenceRecorder.RecordAsync(market.Code, "regular", "ChartScan", "Faulted",
                            "Delayed chart calculation failed during option observation.", timeProvider.GetUtcNow(),
                            TradingEngineEvidenceRecorder.FailureEvidence(ex), cancellationToken);
                    }
                }
            }
        }

        async Task ProcessEntryAsync(SensexEntrySelection? selection, RecoveryWatch? recovery)
        {
            var decision = initialDecision;
            var decisionSnapshotV2 = initialSnapshot;
            var supplementalSensexEntry = false;
            MarketStructureQualitySnapshot? entryStructure = null;
            var persistentDirectionalEntry = false;
            EntryOpportunity? entryOpportunity = null;
            if (selection != null)
            {
                entryOpportunity = selection.Opportunity;
                decision = new(selection.Candidate.Direction,
                    selection.Candidate.Confidence, selection.Candidate.Strategy,
                    selection.Candidate.Reasons);
                supplementalSensexEntry = selection.Supplemental;
                persistentDirectionalEntry = selection.PersistentDirectional;
                decisionSnapshotV2 = SensexEntrySelectionPolicy.DescribeSelection(
                    decisionSnapshotV2!, selection, priceBars);
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code, underlying.Id,
                    latest.OpenTimeUtc, "DecisionSnapshot:v2", decision.Confidence,
                    JsonSerializer.Serialize(decisionSnapshotV2)));
                await db.SaveChangesAsync(cancellationToken);
            }
            if (decision.Direction is null)
            {
                if (market == TradingMarketCatalog.Sensex && partialScan?.Close == close)
                    return; // A price-only pass is not a terminal NoSignal on restart.
                await AuditIfDueAsync(db, market, underlying.Id, latest.OpenTimeUtc, decision,
                    cancellationToken);
                return;
            }
            if (market == TradingMarketCatalog.Sensex && !supplementalSensexEntry && lifecycle is not null &&
                (lifecycle.Direction != decision.Direction ||
                 !SensexSetupLifecyclePolicy.AllowsChampionEntry(lifecycle)))
            {
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                    "EntryTimingRejected", decision.Confidence,
                    [$"The Sensex setup phase {lifecycle.Phase} is not a valid first-entry window.",
                     .. lifecycle.Evidence], cancellationToken);
                return;
            }

            SensexAdaptiveSetupAssessment? adaptiveSetup = null;
            if (market == TradingMarketCatalog.Sensex)
            {
                var timingObservation = SensexTimingResearch.Observe(candles.Select(x =>
                        new StrategyPriceBar(x.OpenTimeUtc, x.Open, x.High, x.Low, x.Close)).ToArray(),
                    decision.Direction.Value, AverageTrueRange(candles.TakeLast(15).ToArray()), now, interval);
                var adaptiveObservation = SensexAdaptiveSetupPolicy.Assess(candles.Select(x =>
                        new StrategyPriceBar(x.OpenTimeUtc, x.Open, x.High, x.Low, x.Close)).ToArray(),
                    decision.Direction.Value, AverageTrueRange(candles.TakeLast(15).ToArray()),
                    Math.Abs(candles[0].Open - candles[0].Close) >
                    AverageTrueRange(candles.TakeLast(15).ToArray()));
                adaptiveSetup = adaptiveObservation;
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code, underlying.Id,
                    latest.OpenTimeUtc, "SensexTimingCandidate", decision.Confidence,
                    JsonSerializer.Serialize(new { timingObservation, adaptiveObservation })));
                await db.SaveChangesAsync(cancellationToken);
                if (!supplementalSensexEntry &&
                    !SensexAdaptiveSetupPolicy.AllowsMomentumEntry(adaptiveObservation))
                {
                    if (SensexAdaptiveSetupPolicy.AllowsPaperResearchEntry(adaptiveObservation))
                    {
                        await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                            "PaperResearchCandidate", decision.Confidence,
                            ["Candidate retained for research only; no position or P&L was created.",
                             .. adaptiveObservation.Concerns], cancellationToken);
                        return;
                    }
                    else
                    {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        "AdaptiveSetupRejected", decision.Confidence,
                        [$"{adaptiveObservation.State} / {adaptiveObservation.Verdict}: " +
                         "momentum entry requires a preferred directional-trend setup.",
                         .. adaptiveObservation.Concerns,
                         .. adaptiveObservation.Limitations], cancellationToken);
                    return;
                    }
                }
                var previousSession = opportunityPrevious;
                var completedSessionBars = candles
                    .Where(value => value.OpenTimeUtc.AddSeconds(value.IntervalSeconds) <= now)
                    .Select(value => new StrategyPriceBar(value.OpenTimeUtc,
                        value.Open, value.High, value.Low, value.Close)).ToArray();
                var openingBars = candles.Take(Math.Min(3, candles.Count)).ToArray();
                var structureAtr = AverageTrueRange(candles.TakeLast(15).ToArray());
                var structure = MarketStructureQualityAnalyzer.Analyze(completedSessionBars,
                    decision.Direction.Value, latest.Close, sensexReference,
                    latest.Close <= 0m ? 0m : structureAtr / latest.Close * 100m,
                    openingBars.Max(value => value.High), openingBars.Min(value => value.Low));
                entryStructure = structure;
                var preQuote = NiftyPreQuoteEntryGatePolicy.Evaluate(localTime,
                    completedSessionBars, previousSession.Select(value => new StrategyPriceBar(
                        value.OpenTimeUtc, value.Open, value.High, value.Low, value.Close)).ToArray(),
                    decision.Direction.Value, structure, MultiTimeframeDecisionPolicy.Analyze(
                        completedSessionBars, decision.Direction, openingBars.Max(value => value.High),
                        openingBars.Min(value => value.Low)), interval, structureAtr,
                    openingBars.Max(value => value.High), openingBars.Min(value => value.Low),
                    strategy: decision.Strategy);
                if (!preQuote.Permitted)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        preQuote.RejectionOutcome, decision.Confidence,
                        preQuote.RejectionOutcome == "MarketLocationRejected"
                            ? [$"{preQuote.LocationContext}.", .. preQuote.Reasons] : preQuote.Reasons,
                        cancellationToken);
                    return;
                }

                var optionInterest = await OptionOpenInterestEntryContext.EvaluateAsync(db,
                    underlying.Id, decision.Direction.Value, latest.Close,
                    AverageTrueRange(candles.TakeLast(15).ToArray()), now, cancellationToken);
                var optionInterestOutcome = !optionInterest.Available
                    ? "OptionOpenInterestUnavailable"
                    : optionInterest.Permitted
                        ? "OptionOpenInterestAccepted"
                        : "OptionOpenInterestBarrierRejected";
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                    optionInterestOutcome, decision.Confidence, optionInterest.Reasons,
                    cancellationToken);
                if (!optionInterest.Permitted) return;

                var sameDirectionExits = from priorPosition in db.MarketPaperPositions.AsNoTracking()
                    join executionInstrument in db.Instruments.AsNoTracking()
                        on priorPosition.ExecutionInstrumentId equals executionInstrument.Id
                    where priorPosition.Market == market.Code && priorPosition.Status != "Active" &&
                          priorPosition.ClosedAtUtc != null && priorPosition.ClosedAtUtc >= sessionStartUtc &&
                          priorPosition.ClosedAtUtc <= now &&
                          (decision.Direction == Direction.Buy
                              ? executionInstrument.Type == InstrumentType.CallOption
                              : executionInstrument.Type == InstrumentType.PutOption)
                    orderby priorPosition.ClosedAtUtc descending
                    select new { priorPosition.OpenedAtUtc, priorPosition.ClosedAtUtc, priorPosition.Status, priorPosition.Strategy,
                        priorPosition.RealisedPnl, priorPosition.EntryPrice, priorPosition.Quantity };
                var priorSameDirectionPosition = await sameDirectionExits.FirstOrDefaultAsync(cancellationToken);
                var priorSameDirectionExit = priorSameDirectionPosition?.ClosedAtUtc;
                if (recovery != null)
                {
                    var sessionOpen = IndexEntrySession.Start(today);
                    var entries = await db.MarketPaperPositions.AsNoTracking().CountAsync(p =>
                        p.Market == market.Code && p.OpenedAtUtc >= sessionOpen &&
                        p.Strategy == decision.Strategy, cancellationToken);
                    if (entries >= 8 || priorSameDirectionExit is { } closed &&
                        recovery.Plan.Start.UtcTicks / TimeSpan.TicksPerMinute - closed.UtcTicks / TimeSpan.TicksPerMinute < 5)
                    {
                        await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "RecoveryEntryLimit",
                            decision.Confidence, [entries >= 8 ? "Eight recovery trades already entered." :
                                "Wait five minute bars after the same-side exit."], cancellationToken);
                        return;
                    }
                }
                var priorIsSpecialty = priorSameDirectionPosition is { } priorSide &&
                    (priorSide.Strategy.StartsWith("Hero Zero|", StringComparison.Ordinal) ||
                     priorSide.Strategy.StartsWith("Expansion Pair|", StringComparison.Ordinal) ||
                     priorSide.Strategy.StartsWith("PaperOnly|Pyramid|", StringComparison.Ordinal));
                if (priorSameDirectionPosition is { } prior && !priorIsSpecialty &&
                    !SensexFullStopReentryPolicy.AllowsEntry(now, prior.ClosedAtUtc, prior.Status,
                        prior.RealisedPnl, prior.EntryPrice, prior.Quantity, options.Value.OptionStopLossPercent))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        "SensexFullStopReentryDeferred", decision.Confidence,
                        ["A full-sized same-direction stop occurred less than ten minutes ago; await a fresh setup."],
                        cancellationToken);
                    return;
                }
                if (persistentDirectionalEntry && !SensexMorningThesisReentryPolicy.AllowsEntry(
                        localTime, true, priorSameDirectionExit))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        "MorningPersistentThesisReentryDeferred", decision.Confidence,
                        ["A same-direction position already exited this morning; thesis re-entry waits until 10:45 IST."],
                        cancellationToken);
                    return;
                }
                var persistentDirectionalContext = persistentDirectionalEntry || (marketStateV2 is not null &&
                    ProfessionalTradeFramework.Map(marketStateV2) == ProfessionalTradeRegime.Directional);
                var reentry = StructuralReentryPolicy.EvaluateSensex(priceBars
                        .Where(bar => bar.OpenTimeUtc.AddSeconds(interval) <= now).ToArray(),
                    decision.Direction.Value, priorSameDirectionExit, persistentDirectionalContext,
                    persistentDirectionalEntry && !priorIsSpecialty && priorSameDirectionPosition?.RealisedPnl > 0m
                        ? priorSameDirectionPosition.OpenedAtUtc : null, interval);
                // A persistent thesis is not fresh post-exit evidence. Continuation bases remain eligible.
                if (!reentry.Permitted)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        "StructuralReentryRejected", decision.Confidence, reentry.Reasons, cancellationToken);
                    return;
                }

                // A specialty close cannot hide the last regular same-side trade,
                // including for the post-cooldown level retest.
                var recentRegular = priorIsSpecialty
                    ? await sameDirectionExits.Where(value =>
                        !value.Strategy.StartsWith("Hero Zero|") && !value.Strategy.StartsWith("Expansion Pair|") &&
                        !value.Strategy.StartsWith("PaperOnly|Pyramid|")).FirstOrDefaultAsync(cancellationToken)
                    : priorSameDirectionPosition;
                if (SensexFailedSetupReentryPolicy.Blocks(now, recentRegular?.ClosedAtUtc,
                        recentRegular?.Status, recentRegular?.RealisedPnl, marketStateV2, decision.Direction.Value))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        SensexFailedSetupReentryPolicy.Rejection, decision.Confidence,
                        [$"The last regular {(decision.Direction == Direction.Buy ? "CE" : "PE")} entry failed at a loss. " +
                         "Same-side re-entry across strikes waits for stronger directional follow-through or the 15-minute reset; " +
                         $"current regime {marketStateV2?.State}, efficiency {marketStateV2?.DirectionalEfficiency:P0}."],
                        cancellationToken);
                    return;
                }

                var cashOpen = new DateTimeOffset(today.ToDateTime(market.SessionStart), india.Offset);
                var retry = SensexWeakRetryEntryPolicy.Evaluate(priceBars, decision.Direction.Value,
                    cashOpen, now, interval, recentRegular?.ClosedAtUtc, recentRegular?.Status,
                    recentRegular?.RealisedPnl, marketStateV2);
                if (!retry.Permitted)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        retry.Rejection!, decision.Confidence, retry.Reasons, cancellationToken);
                    return;
                }
                var stalled = SensexStalledTrendEntryPolicy.Evaluate(persistentDirectionalEntry,
                    priceBars, decision.Direction.Value, cashOpen, now, interval);
                if (!stalled.Permitted)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        stalled.Rejection!, decision.Confidence, stalled.Reasons, cancellationToken);
                    return;
                }

                if (interval == 60 && decision.Strategy == DirectionalParticipationPolicy.SensexStrategy)
                {
                    // The original decision, not a specific strike or process-local
                    // timer, owns the retry boundary across restarts and feed switches.
                    var saved = await db.MarketStrategyAudits.AsNoTracking()
                        .Where(a => a.Market == market.Code && a.UnderlyingInstrumentId == underlying.Id &&
                            a.CandleTimeUtc >= sessionStartUtc && a.CandleTimeUtc <= latest.OpenTimeUtc &&
                            a.Outcome == SensexContinuationEntryPolicy.Deferred)
                        .OrderByDescending(a => a.CandleTimeUtc).Select(a => a.ReasonsJson)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (saved is not null && SensexContinuationEntryPolicy.BlocksRetry(
                        JsonSerializer.Deserialize<SensexContinuationHold>(saved), decision.Strategy,
                        decision.Direction.Value, priceBars))
                    {
                        await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                            SensexContinuationEntryPolicy.Waiting, decision.Confidence,
                            ["Same-side Sensex continuation is waiting for a reclaim or a reset of the prior move."],
                            cancellationToken);
                        return;
                    }
                }

                var lastOppositeExit = await (from priorPosition in db.MarketPaperPositions.AsNoTracking()
                    join executionInstrument in db.Instruments.AsNoTracking()
                        on priorPosition.ExecutionInstrumentId equals executionInstrument.Id
                    where priorPosition.Market == market.Code && priorPosition.Status != "Active" &&
                          priorPosition.ClosedAtUtc != null && priorPosition.ClosedAtUtc >= sessionStartUtc &&
                          (decision.Direction == Direction.Buy
                              ? executionInstrument.Type == InstrumentType.PutOption
                              : executionInstrument.Type == InstrumentType.CallOption)
                    orderby priorPosition.ClosedAtUtc descending
                    select priorPosition.ClosedAtUtc).FirstOrDefaultAsync(cancellationToken);
                var flipDecision = DirectionFlipCooldownPolicy.Evaluate(lastOppositeExit, now);
                if (!flipDecision.Permitted)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        "DirectionFlipCooldown", decision.Confidence, flipDecision.Reasons,
                        cancellationToken);
                    return;
                }
            }
            else if (market == TradingMarketCatalog.NaturalGas)
            {
                var entriesToday = await db.MarketPaperPositions.AsNoTracking().CountAsync(value =>
                    value.Market == market.Code && value.OpenedAtUtc >= sessionStartUtc,
                    cancellationToken);
                if (entriesToday >= NaturalGasMiniPositionPolicy.MaximumEntriesPerSession)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "SessionEntryLimit",
                        decision.Confidence, ["Natural Gas Mini session entry limit is reached."], cancellationToken);
                    return;
                }
                var reentryCutoff = now.AddMinutes(-NaturalGasMiniPositionPolicy.ReentryCooldownMinutes);
                if (await db.MarketPaperPositions.AsNoTracking().AnyAsync(value =>
                        value.Market == market.Code && value.OpenedAtUtc >= reentryCutoff,
                        cancellationToken))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "ReentryCooldown",
                        decision.Confidence, ["Natural Gas Mini 90-minute re-entry cooldown is active."], cancellationToken);
                    return;
                }
            }

            var preferredInTheMoneySteps = market == TradingMarketCatalog.Sensex && marketStateV2 is not null &&
                                          ProfessionalTradeFramework.Map(marketStateV2) ==
                                          ProfessionalTradeRegime.Directional ? 1 : 0;
            var sensexExpiryRolled = market == TradingMarketCatalog.Sensex &&
                await db.Instruments.AsNoTracking().AnyAsync(value => value.IsActive &&
                    value.Exchange == market.Exchange && value.TradingSymbol.StartsWith(market.ExecutionUnderlying) &&
                    value.ExpiryDate == today && (decision.Direction == Direction.Buy
                        ? value.Type == InstrumentType.CallOption : value.Type == InstrumentType.PutOption), cancellationToken);
            var execution = recovery?.Early?.Contract ?? recovery?.Contract ?? await SelectExecutionInstrumentAsync(db, market, decision.Direction.Value,
                latest.Close, today, preferredInTheMoneySteps, cancellationToken);
            if (execution is null)
            {
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "InstrumentUnavailable",
                    decision.Confidence,
                    [sensexExpiryRolled
                        ? "No eligible next-expiry Sensex option contract is synchronised."
                        : "No eligible execution contract is synchronised."], cancellationToken);
                return;
            }
            if (market == TradingMarketCatalog.Sensex)
            {
                var daysToExpiry = execution.ExpiryDate is { } expiry
                    ? Math.Max(0, expiry.DayNumber - today.DayNumber)
                    : -1;
                var evidenceGate = SensexAdaptiveSetupPolicy.EvaluateEvidenceGate(
                    adaptiveSetup!, localTime, daysToExpiry, decision.Confidence,
                    rolledFromSameDayExpiry: sensexExpiryRolled);
                if (!evidenceGate.Permitted && (!supplementalSensexEntry || interval == 60 && recovery == null || decision.Strategy==SensexEntrySelectionPolicy.RepeatedTurn))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        "EvidenceGateRejected", decision.Confidence,
                        [$"Sensex evidence gate rejected a {daysToExpiry}-DTE entry at {localTime:HH:mm} IST.",
                         .. evidenceGate.Reasons], cancellationToken);
                    return;
                }
            }
            if (await db.MarketPaperPositions.AnyAsync(value => value.Market == market.Code &&
                    value.ExecutionInstrumentId == execution.Id && value.Status == "Active", cancellationToken))
            {
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "DuplicateActiveContract",
                    decision.Confidence, ["An active position already uses the selected option contract."], cancellationToken);
                return;
            }

            entryTimings[market.Code].Enter("OptionQuote");
            var candidateAt = timeProvider.GetUtcNow();
            SensexContinuationFeed.Fill? recoveryFill = null;
            EntryQuoteAcquisition.Receipt entryQuote;
            var window = recovery is { Plan.Stage: RecoveryStage.Signal, Early: null } ? null : OptionPremiumResponsePolicy.Prepare(market.Code, execution.Type, priceBars,
                interval, latest.OpenTimeUtc.AddSeconds(interval));
            var premiumTask = EntryPremiumResponse.ReadAsync(window, execution.GrowwSymbol, latest.Source,
                gateway, timeProvider, recovery?.Plan.Start.AddMinutes(1) ?? entryOpportunity?.ExpiresAtUtc, cancellationToken);
            if (recovery is { Plan.Stage: RecoveryStage.Signal } && handoff.Retry?.Fill == null)
            {
                entryTimings[market.Code].Enter("OptionDipSignal");
                var trace = new SensexContinuationFeed.WatchTrace();
                var signalTask = recovery.WatchSignalAsync(trace, cancellationToken);
                await JoinWatchAsync(signalTask, premiumTask);
                entryTimings[market.Code].RecordScheduledWait(trace.ScheduledWait);
                entryTimings[market.Code].Enter("OptionDipAudit");
                var detail = trace.Describe(recovery.Plan, recovery.Engine);
                if (recovery.Engine.AwaitingStrike is not { } selected)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "RecoveryNotFilled",
                        decision.Confidence, [$"{recovery.Contract.TradingSymbol}: {detail}"], cancellationToken);
                    return;
                }
                // Retain the fallback until the early offer passes the normal admission checks.
                if (recoverySession is { } confirmedSession)
                    recoverySession = confirmedSession with { Generation = trace.Generation };
                confirmedContract = recovery.Panel.Contracts[selected * recovery.Plan.Setup.Side];
                if (recovery.Early is not { } early || await signalTask is not { } first ||
                    !early.Feed.Current(early.Panel, early.Binding, early.Plan, first, timeProvider.GetUtcNow()))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "RecoverySignalObserved",
                        decision.Confidence, [recovery.Plan.Minute >= 344
                            ? "No current first rebound; no deferred entry at cutoff."
                            : $"{recovery.Contract.TradingSymbol}: rebound confirmed; evaluate strike {selected} next minute. No entry yet.", detail],
                        cancellationToken);
                    return;
                }
                recovery = early;
                recoveryFill = first;
            }
            if (recovery != null)
            {
                entryTimings[market.Code].Enter("OptionDipRecovery");
                var trace = new SensexContinuationFeed.WatchTrace();
                // This offer is from the independent option socket, not either cash
                // route. Never refresh its timestamp or infer a fill on a new book.
                if (recoveryFill == null && handoff.Retry?.Fill is { } offer && recovery.Feed.Current(recovery.Panel,
                    recovery.Binding, recovery.Plan, offer, timeProvider.GetUtcNow()))
                {
                    recovery.Engine.Cancel();
                    recoveryFill = offer;
                }
                else if (recoveryFill == null && handoff.Retry?.Watch?.BeforeSignal == null)
                {
                    // Observe the crossing while loading the closed premium bars.
                    // Both checks must finish under the original quote deadline.
                    var watchTask = recovery.Feed.WatchAsync(recovery.Panel, recovery.Binding,
                        recovery.Engine, recovery.Plan, cancellationToken, trace);
                    await JoinWatchAsync(watchTask, premiumTask);
                    recoveryFill = await watchTask;
                }
                await premiumTask;
                entryTimings[market.Code].RecordScheduledWait(trace.ScheduledWait);
                entryTimings[market.Code].Enter("OptionRecoveryValidation");
                if (recoveryFill == null)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "RecoveryNotFilled",
                        decision.Confidence, [$"{execution.TradingSymbol}: {trace.Describe(recovery.Plan, recovery.Engine)}"],
                        cancellationToken);
                    return;
                }
                entryQuote = new(recoveryFill.Tick.Quote, recoveryFill.Tick.Received, false);
            }
            else
            {
                var quoteTask = ReadEntryQuoteAsync(market, execution.TradingSymbol, entryOpportunity, latest.Source, cancellationToken);
                await Task.WhenAll(quoteTask, premiumTask);
                entryQuote = await quoteTask;
            }
            var premiumResponse = await premiumTask;
            var quote = entryQuote.Quote;
            var quoteReceivedAt = entryQuote.ReceivedAtUtc;
            async Task RecheckRouteAsync(RecoveryWatch watch, SensexContinuationFeed.Fill fill)
            {
                var retry = (watch.Confirmation != null || watch.BeforeSignal != null) && watch.Panel.Generation == fill.Generation &&
                    handoff.Request(watch.Plan.Start, new(watch, fill));
                if (retry)
                {
                    if (watch.Confirmation != null)
                    {
                        recoveryEngine = watch.Confirmation;
                        confirmedContract = watch.Binding;
                    }
                    lastEvaluated.TryRemove(market.Code, out _);
                }
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                    retry ? "RecoveryFeedRecheck" : "RecoveryExpired", decision.Confidence,
                    [retry ? "Cash route changed; rechecking the same option confirmation on fresh inputs." :
                        "No further same-minute recheck permitted after route change."], cancellationToken);
            }
            if (recovery != null && recoveryFill != null && RecoveryRouteChanged())
            {
                await RecheckRouteAsync(recovery, recoveryFill);
                return;
            }
            if (recovery == null && PaperDataSource.Of(gateway, market.Code) != latest.Source)
            {
                lastEvaluated.TryRemove(market.Code, out _);
                throw new GrowwApiException("Paper provider changed; refresh the setup from the new candle stream.", "PAPER_SOURCE_CHANGED");
            }
            var signalAt = recoveryFill?.Tick.Received ?? candidateAt;
            entryTimings[market.Code].Enter("EntryExposure");
            var entry = market.ExecuteOptions ? quote.OfferPrice ?? quote.LastPrice : quote.LastPrice;
            if (entry <= 0)
            {
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "OptionQuoteUnavailable",
                    decision.Confidence, [$"No positive entry quote for {execution.TradingSymbol}."], cancellationToken);
                return;
            }
            var tick = execution.TickSize > 0
                ? InstrumentPriceIncrement.FromGrowwInstrumentMaster(execution.TickSize)
                : 0.05m;
            var executionDirection = market.ExecuteOptions ? Direction.Buy : decision.Direction.Value;
            decimal stop;
            decimal target;
            int quantity;
            if (market == TradingMarketCatalog.NaturalGas)
            {
                if (!NaturalGasMiniPositionPolicy.IsSupportedContract(execution.LotSize))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "ContractRejected",
                        decision.Confidence,
                        [$"Natural Gas Mini lot size is {execution.LotSize}; expected official lot size " +
                         $"{NaturalGasMiniPositionPolicy.ExpectedLotSize}. No call was issued."],
                        cancellationToken);
                    return;
                }
                var recent = candles.TakeLast(12).ToArray();
                var atr = AverageTrueRange(recent);
                var structuralStop = executionDirection == Direction.Buy
                    ? RoundToTick(recent.Min(value => value.Low) - atr * 0.25m, tick)
                    : RoundToTick(recent.Max(value => value.High) + atr * 0.25m, tick);
                stop = RoundToTick(NaturalGasMiniPositionPolicy.WidenStop(
                    executionDirection, entry, structuralStop, atr), tick);
                var structuralRisk = Math.Abs(entry - stop);
                target = RoundToTick(executionDirection == Direction.Buy
                    ? entry + structuralRisk * NaturalGasMiniPositionPolicy.TargetRiskMultiple
                    : entry - structuralRisk * NaturalGasMiniPositionPolicy.TargetRiskMultiple, tick);
                quantity = NaturalGasMiniPositionPolicy.FixedQuantity;
                if (!PaperPriceGeometryPolicy.IsValid(executionDirection, entry, stop, target))
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "InvalidPriceGeometry",
                        decision.Confidence,
                        [$"Rejected {executionDirection} call because entry {entry}, stop {stop}, and target {target} are not directionally valid."],
                        cancellationToken);
                    return;
                }
            }
            else
            {
                (stop, target) = SensexOptionAdmissionPolicy.ProtectivePrices(
                    entry, options.Value.OptionStopLossPercent, tick);
                var configuredLots = lotConfiguration.ForMarket(market.Code);
                quantity = checked(execution.LotSize * configuredLots);
            }
            ProfessionalTradePlan? professionalPlan = null;
            if (market == TradingMarketCatalog.Sensex && marketStateV2 is not null)
            {
                var daysToExpiry = execution.ExpiryDate is { } planExpiry
                    ? Math.Max(0, planExpiry.DayNumber - today.DayNumber) : 10;
                var correlatedNiftyExposure = await HasActiveNiftyExposureAsync(db,
                    decision.Direction.Value, sessionStartUtc, cancellationToken);
                var professionalContext = new ProfessionalTradeAssessmentInput(
                    market.Code, persistentDirectionalEntry ? ProfessionalTradeRegime.Directional :
                        ProfessionalTradeFramework.Map(marketStateV2), decision.Confidence,
                    sensexRelativeVolume, adaptiveSetup?.RoomToOpposingLevelAtr, null, null, null,
                    daysToExpiry, null, null,
                    0m,
                    correlatedNiftyExposure, 0,
                    supplementalSensexEntry || adaptiveSetup?.Setup == "ContinuationOrRetest");
                professionalPlan = SensexOptionAdmissionPolicy.Evaluate(new(quote,
                    options.Value.OptionStopLossPercent, tick, execution.LotSize, professionalContext)).Plan;
                if (professionalPlan is not { Permitted: true })
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                        "ProfessionalPlanRejected", decision.Confidence,
                        professionalPlan?.Reasons ?? ["Invalid Sensex option admission inputs."], cancellationToken);
                    return;
                }
                // The saved lot count is a ceiling; the common cost-inclusive budget
                // determines whole lots after admission.
            }
            if (premiumResponse is { Reject: true })
            {
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc,
                    OptionPremiumResponsePolicy.Rejection, decision.Confidence,
                    [premiumResponse.Reason(execution.TradingSymbol)], cancellationToken);
                return;
            }
            OptionRiskBudgetDecision? riskBudget = null;
            if (market.ExecuteOptions)
            {
                riskBudget = OptionRiskBudgetPolicy.Size(entry, stop, execution.LotSize,
                    lotConfiguration.ForMarket(market.Code), market.Exchange);
                quantity = riskBudget.Quantity;
                if (quantity == 0)
                {
                    await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "RiskBudgetRejected",
                        decision.Confidence, ["Selected lots or option stop geometry are invalid."], cancellationToken);
                    return;
                }
            }
            var approvedAt = timeProvider.GetUtcNow();
            SensexReasoningSnapshot? reasoning = null;
            if (market == TradingMarketCatalog.Sensex)
            {
                if (interval == 60 && SensexContinuationEntryPolicy.Assess(decision.Strategy,
                    decision.Direction.Value, priceBars, quote.BidPrice, quote.OfferPrice, stop, quantity) is { } hold)
                {
                    db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code, underlying.Id, latest.OpenTimeUtc,
                        SensexContinuationEntryPolicy.Deferred, decision.Confidence, JsonSerializer.Serialize(hold)));
                    await db.SaveChangesAsync(cancellationToken);
                    return;
                }
                var recentCutoff = now.AddMinutes(-60);
                var sameSide = await (from p in db.MarketPaperPositions.AsNoTracking()
                    join i in db.Instruments.AsNoTracking() on p.ExecutionInstrumentId equals i.Id
                    where p.Market == market.Code && i.Type == execution.Type &&
                        (p.Status == "Active" || p.ClosedAtUtc >= recentCutoff)
                    select new { p.Status, p.RealisedPnl }).ToListAsync(cancellationToken);
                var charges = PaperTradingCostModel.CalculateOptionCharges([
                    new(PaperOptionTransactionSide.Buy, entry, quantity),
                    new(PaperOptionTransactionSide.Sell, target, quantity)], market.Exchange).Total;
                decimal? quoteAge = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds) is { } sourceAt
                    ? (decimal)(timeProvider.GetUtcNow() - sourceAt).TotalSeconds : null;
                reasoning = SensexTradeReasoning.Assess(candles.Select(x => new StrategyPriceBar(
                        x.OpenTimeUtc, x.Open, x.High, x.Low, x.Close)).ToArray(), decision.Direction.Value,
                    AverageTrueRange(candles.TakeLast(15).ToArray()), entry, stop, target, quantity,
                    quote.BidPrice, quote.OfferPrice, quoteAge, charges,
                    sameSide.Count(x => x.Status == "Active"),
                    sameSide.Count(x => x.Status != "Active" && x.RealisedPnl < 0));
            }
            entryTimings[market.Code].Enter("EntryRevalidation");
            var recordedStrategy = decision.Strategy;
            if(entryOpportunity is {} intent && !await OpportunityStillValidAsync(db,market,underlying,latest,intent,priceBars,cancellationToken))
            {
                await AddAuditAsync(db,market,underlying.Id,latest.OpenTimeUtc,"OpportunityExpired",decision.Confidence,
                    ["The same entry attempt expired or lost its approved price area."],cancellationToken);
                return;
            }
            var breakout = market == TradingMarketCatalog.Sensex
                ? SensexBreakoutAtFill.Freeze(recordedStrategy, decision.Direction.Value, priceBars, interval) : null;
            var spotSample = breakout is not null ? new SensexFillSpotSample(protectionQuotes?.SensexSpot) : null;
            // A rebound watch can outlive the initial controls snapshot. Re-read
            // the same global switch before creating a position or waking the mirror.
            if (recovery == null && market == TradingMarketCatalog.Sensex &&
                await EfPaperKillSwitchService.ActiveAsync(db, cancellationToken))
            {
                recoveryEngine?.Cancel();
                confirmedContract = null;
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "PaperKillSwitch",
                    decision.Confidence, ["Paper kill switch activated before entry."], cancellationToken);
                return;
            }
            if (recovery != null && (recoveryFill == null ||
                !await CanCommitRecoveryAsync(db, recovery, recoveryFill, lotConfiguration.SensexLots,
                    scope.ServiceProvider, cancellationToken)))
            {
                if (recoveryFill != null && RecoveryRouteChanged(recovery))
                {
                    await RecheckRouteAsync(recovery, recoveryFill);
                    return;
                }
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "RecoveryExpired",
                    decision.Confidence, ["Quote, session, position, provider or risk state changed before entry."], cancellationToken);
                return;
            }
            if (market == TradingMarketCatalog.Sensex && recovery == null &&
                await db.MarketPaperPositions.AsNoTracking().AnyAsync(p => p.Market == market.Code &&
                    p.ExecutionInstrumentId == execution.Id && (p.Status == "Active" ||
                        p.OpenedAtUtc >= latest.OpenTimeUtc.AddSeconds(interval)), cancellationToken))
            {
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "DuplicateActiveContract",
                    decision.Confidence, ["The selected contract was already taken."], cancellationToken);
                return;
            }
            var filledAt = timeProvider.GetUtcNow();
            if(entryOpportunity is {} opportunityExpiry && filledAt>opportunityExpiry.ExpiresAtUtc)
            {
                await AddAuditAsync(db,market,underlying.Id,latest.OpenTimeUtc,"OpportunityExpired",decision.Confidence,
                    ["The entry deadline passed during input persistence."],cancellationToken);
                return;
            }
            if (breakout?.Lost(spotSample?.Quote, filledAt) == true)
            {
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "ResumptionBreakLostBeforeEntry",
                    decision.Confidence, [$"Fresh Sensex spot {spotSample!.Quote!.LastPrice} lost the breakout level {breakout.Level} and signal candle boundary {breakout.CandleBoundary} before entry."], cancellationToken);
                return;
            }
            if (filledAt - quoteReceivedAt > TimeSpan.FromSeconds(marketOptions.Value.MaximumAgeSeconds))
            {
                lastEvaluated.TryRemove(market.Code,out _);
                await AddAuditAsync(db, market, underlying.Id, latest.OpenTimeUtc, "EntryQuoteExpired",
                    decision.Confidence, ["Entry processing outlived the quote freshness limit; re-evaluate on the next candle."], cancellationToken);
                return;
            }
            var position = new MarketPaperPosition(Guid.NewGuid(), market.Code, underlying.Id,
                execution.Id, market == TradingMarketCatalog.NaturalGas
                    ? $"Manual execution alert · {decision.Strategy}" : recordedStrategy,
                executionDirection, quantity, entry, stop, target, filledAt)
            {
                EntryConfidenceJson = market == TradingMarketCatalog.Sensex
                    ? EntryConfidenceReview.Intraday(market.Code, filledAt, latest.OpenTimeUtc.AddSeconds(interval),
                        decision.Direction.Value, entryStructure, marketStateV2, premiumResponse,
                        entry, stop, target, quantity, quote.BidPrice, quote.OfferPrice, adaptiveSetup?.RoomToOpposingLevelAtr).ToJson()
                    : null
            };
            if (recovery?.Plan.FirstRebound == true)
            {
                recoveryEngine?.Cancel();
                confirmedContract = null;
            }
            db.MarketPaperPositions.Add(position);
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code, underlying.Id, latest.OpenTimeUtc,
                "PaperPositionOpened",
                decision.Confidence, JsonSerializer.Serialize(new
                {
                    positionId = position.Id,
                    strategy = decision.Strategy,
                    entryClock = new { candleClose = latest.OpenTimeUtc.AddSeconds(interval), signalAt,
                        approvedAt, paperAt = filledAt, receivedAtUtc = quoteReceivedAt, confirmedTickAt = recoveryFill?.Intent.At },
                    reasoning, professionalPlan, riskBudget, premiumResponse,
                    entryReview = market == TradingMarketCatalog.Sensex ? new {
                        setup = recordedStrategy, regime = marketStateV2?.State.ToString(),
                        configuredLots = lotConfiguration.ForMarket(market.Code), lotSize = execution.LotSize,
                        approvedUnits = riskBudget?.Quantity, plannedRisk = riskBudget?.PlannedLoss,
                        advisoryFraction = professionalPlan?.QuantityFraction } : null,
                    appliedExitPlan = ProfessionalExitPolicy.For(MarketOptionPositionPolicy.Regime(recordedStrategy)),
                    professionalPlanIsAdmissionAdvisory = true,
                    adaptiveSetup,
                    supplementalSensexEntry,
                    liveMirrorCandidate = market == TradingMarketCatalog.Sensex && stop > .05m,
                    underlyingDirection = decision.Direction.ToString(),
                    quoteSnapshot = market == TradingMarketCatalog.Sensex ? quote : null,
                    direction = executionDirection.ToString(),
                    confidence = decision.Confidence,
                    entry,
                    initialStop = stop,
                    target,
                    quantity,
                    execution = execution.TradingSymbol,
                    timing = market == TradingMarketCatalog.Sensex
                        ? SensexTimingResearch.Observe(candles.Select(x => new StrategyPriceBar(
                            x.OpenTimeUtc, x.Open, x.High, x.Low, x.Close)).ToArray(), decision.Direction.Value,
                            AverageTrueRange(candles.TakeLast(15).ToArray()), timeProvider.GetUtcNow(), interval)
                        : null,
                    evaluationStartedAtUtc = now,
                    quoteReceivedAtUtc = quoteReceivedAt,
                    paperEntryRecordedAtUtc = filledAt,
                    reasons = decision.Reasons, opportunity=entryOpportunity, recovery = recoveryFill?.Intent
                })));
            if (market == TradingMarketCatalog.Sensex)
            {
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code, underlying.Id,
                    latest.OpenTimeUtc, "TradeResearchLink:v2", decision.Confidence,
                    JsonSerializer.Serialize(new
                    {
                        positionId = position.Id,
                        decisionCandleTimeUtc = latest.OpenTimeUtc,
                        executionInstrumentId = execution.Id,
                        execution = execution.TradingSymbol,
                        entry,
                        initialStop = stop,
                        target,
                        strategy = recordedStrategy,
                        supplementalSensexEntry
                    })));
            }
            entryTimings[market.Code].Enter("EntryCommit");
            await db.SaveChangesAsync(cancellationToken);
            if (market == TradingMarketCatalog.Sensex)
            {
                liveWakeSignal.Notify();
                liveWakeSignal.Observe(new(position.Id, "SENSEX", "Intraday", execution.TradingSymbol,
                    quantity, entry, signalAt, filledAt));
            }
        }
    }

    private async Task<EntryQuoteAcquisition.Receipt> ReadEntryQuoteAsync(TradingMarketDefinition market,
        string symbol, EntryOpportunity? opportunity, string source, CancellationToken token)
    {
        if (market != TradingMarketCatalog.Sensex)
        {
            var quote = await gateway.GetQuoteAsync(new(market.Exchange, market.ExecutionSegment, symbol), token);
            return new(quote, timeProvider.GetUtcNow(), false);
        }
        try
        {
            return await EntryQuoteAcquisition.ReadAsync(gateway.GetQuoteAsync, protectionQuotes,
                new(market.Exchange,market.ExecutionSegment,symbol),timeProvider,
                TimeSpan.FromSeconds(marketOptions.Value.MaximumAgeSeconds),opportunity?.ExpiresAtUtc,token,source);
        }
        catch(TimeoutException)
        {
            // Retry the still-current setup on the next normal engine tick,
            // rather than consuming its candle because one read timed out.
            lastEvaluated.TryRemove(market.Code,out _);
            throw;
        }
    }

    private async Task<bool> OpportunityStillValidAsync(TradingDbContext db,TradingMarketDefinition market,
        Instrument underlying,Candle original,EntryOpportunity opportunity,IReadOnlyList<StrategyPriceBar> known,
        CancellationToken token)
    {
        IReadOnlyList<StrategyPriceBar> bars=known;
        var now=timeProvider.GetUtcNow();
        if(now>=opportunity.PatternAtUtc.AddSeconds(original.IntervalSeconds))
            bars=(await db.Candles.AsNoTracking().Where(c=>c.InstrumentId==underlying.Id &&
                    c.IntervalSeconds==original.IntervalSeconds && c.Source==original.Source &&
                    c.OpenTimeUtc<=now.AddSeconds(-original.IntervalSeconds))
                .OrderByDescending(c=>c.OpenTimeUtc).Take(30).Select(c=>new StrategyPriceBar(c.OpenTimeUtc,
                    c.Open,c.High,c.Low,c.Close)).ToArrayAsync(token)).OrderBy(c=>c.OpenTimeUtc).ToArray();
        var checkedAt=timeProvider.GetUtcNow();
        var sourceChanged=PaperDataSource.Of(gateway,market.Code)!=original.Source;
        return !sourceChanged && bars.Count>0 && EntryOpportunityPolicy.AllowsExecution(opportunity,checkedAt,bars[^1].Close,bars);
    }

    private async Task ManagePositionsAsync(TradingDbContext db, TradingMarketDefinition market,
        Guid positionId, bool protectionOnly, CancellationToken cancellationToken)
    {
        var active = await db.MarketPaperPositions.Where(value => value.Id == positionId && value.Market == market.Code &&
            value.Status == "Active" && !value.Strategy.StartsWith("Hero Zero|") &&
            !value.Strategy.StartsWith(IntradayExpansionPairService.StrategyPrefix))
            .ToListAsync(cancellationToken);
        foreach (var position in active)
        {
            var instrument = await db.Instruments.AsNoTracking().FirstOrDefaultAsync(value =>
                value.Id == position.ExecutionInstrumentId, cancellationToken);
            if (instrument is null)
            {
                LogMissingExecutionInstrument(logger, market.Code, position.Id, position.ExecutionInstrumentId);
                throw new InvalidOperationException("Active position execution instrument is unavailable.");
            }
            GrowwQuote quote;
            try
            {
                var request = new GrowwQuoteRequest(market.Exchange, market.ExecutionSegment, instrument.TradingSymbol);
                quote = protectionQuotes?.TryGet(request, timeProvider.GetUtcNow(), out var cachedQuote, position.OpenedAtUtc) == true
                    ? cachedQuote : await gateway.GetQuoteAsync(request, cancellationToken);
            }
            catch (GrowwApiException exception)
            {
                LogPositionQuoteUnavailable(logger, market.Code, position.Id,
                    instrument.TradingSymbol, exception);
                throw;
            }
            var price = quote.LastPrice;
            if (price <= 0) throw new InvalidOperationException("Active position quote is non-positive.");
            // Timestamp the observed quote after retrieval, not before a potentially slow cycle.
            var observedAt = timeProvider.GetUtcNow();
            var manualExitRequested = await ManualTradeExitRequest.ExistsAsync(db, market.Code,
                position.Id, cancellationToken);
            var targetRiskMultiple = market == TradingMarketCatalog.NaturalGas
                ? NaturalGasMiniPositionPolicy.TargetRiskMultiple : 1m;
            var initialRisk = market.Code is "sensex"
                ? MarketOptionPositionPolicy.InitialRiskForSavedPosition(
                    position.EntryPrice, position.InitialStopLoss, position.Target)
                : Math.Abs(position.Target - position.EntryPrice) / targetRiskMultiple;
            var positionRegime = MarketOptionPositionPolicy.Regime(position.Strategy);
            var exitPlan = MarketOptionPositionPolicy.ExitPlan(market.Code, position.Strategy);
            var favourable = position.Direction == Direction.Buy ? price - position.EntryPrice : position.EntryPrice - price;
            var favourableExtreme = price;
            var trailing = position.StopLoss;
            var previousStop = position.StopLoss;
            var expectedUnderlyingDirection = market.ExecuteOptions
                ? instrument.Type == InstrumentType.PutOption ? Direction.Sell : Direction.Buy
                : position.Direction;
            var india = TimeZoneInfo.ConvertTime(observedAt, IndiaTimeZone);
            var forced = market != TradingMarketCatalog.NaturalGas &&
                         TimeOnly.FromDateTime(india.DateTime) >= market.SessionEnd.AddMinutes(-15);
            var priorStopHit = position.Direction == Direction.Buy ? price <= previousStop : price >= previousStop;
            var invalidation = !protectionOnly && !priorStopHit && !forced &&
                               market is { Code: "sensex" } &&
                               market.ExecuteOptions && !manualExitRequested &&
                               options.Value.UnderlyingTrendInvalidationEnabled
                ? await EvaluateUnderlyingInvalidationAsync(db, position.UnderlyingInstrumentId,
                    expectedUnderlyingDirection, position.OpenedAtUtc, observedAt, cancellationToken)
                : new UnderlyingTrendInvalidationResult(false, 0m, []);
            var differentiatedRunner = DifferentiatedRunnerPolicy.Eligible(
                options.Value.DifferentiatedRunnerEnabled && !protectionOnly &&
                !invalidation.ShouldExit && !priorStopHit &&
                market.Code is "sensex" && options.Value.TargetExtensionEnabled &&
                DifferentiatedRunnerPolicy.AllowsTargetExtension(
                    MarketOptionPositionPolicy.AllowsTargetExtension(position.Strategy), invalidation.RunnerStructureIntact),
                position.Quantity, position.RemainingQuantity, position.PartialExitQuantity > 0,
                invalidation.RunnerStructureIntact, initialRisk > 0m ? favourable / initialRisk : 0m);
            var tick = instrument.TickSize > 0m
                ? InstrumentPriceIncrement.FromGrowwInstrumentMaster(instrument.TickSize)
                : .05m;
            if (market == TradingMarketCatalog.NaturalGas)
            {
                trailing = NaturalGasMiniPositionPolicy.ApplyTrailingStop(position.Direction,
                    position.EntryPrice, trailing, price, initialRisk);
            }
            else
            {
                if (!favourablePriceByPosition.TryGetValue(position.Id, out var favourablePrice))
                {
                    favourablePrice = position.EntryPrice;
                    if (!protectionOnly)
                    {
                    var prefix = $"PositionSample:{position.Id:N}:";
                    var samples = await db.MarketStrategyAudits.AsNoTracking().Where(value =>
                            value.Market == market.Code && value.Outcome.StartsWith(prefix))
                        .Select(value => value.ReasonsJson).ToListAsync(cancellationToken);
                    var prices = samples.Select(value => SensexResearchAuditParser.Parse(value, "price"))
                        .Where(value => value.HasValue).Select(value => value!.Value.Value).ToArray();
                    favourablePrice = prices.Length == 0 ? position.EntryPrice
                        : position.Direction == Direction.Buy ? prices.Max() : prices.Min();
                    }
                }
                favourablePrice = position.Direction == Direction.Buy
                    ? Math.Max(favourablePrice, price) : Math.Min(favourablePrice, price);
                favourablePriceByPosition[position.Id] = favourablePrice;
                favourableExtreme = favourablePrice;
                trailing = MarketOptionPositionPolicy.ProtectedStop(position.Direction,
                    position.EntryPrice, initialRisk, favourablePrice, position.StopLoss,
                    position.RemainingQuantity, exitPlan, market.Exchange, differentiatedRunner, tick);
            }
            var reversal = ConfirmedReversalResponse(market, invalidation, position.Direction,
                position.EntryPrice, price, trailing,
                options.Value.ProtectProfitableConfirmedReversals,
                options.Value.ReversalProfitLockFraction, tick);
            var reversalExit = reversal.ShouldExit;
            var reversalProtection = reversal.ProtectProfit;
            trailing = reversal.Stop;
            position.Mark(price, trailing, observedAt);
            if (reversalExit || reversalProtection && position.StopLoss != previousStop)
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                    position.UnderlyingInstrumentId, observedAt,
                    $"ConfirmedReversal:{position.Id:N}", invalidation.EvidenceScore,
                    JsonSerializer.Serialize(new { positionId = position.Id, price,
                        action = reversalExit ? "Exit" : "ProtectProfit",
                        previousStop, currentStop = position.StopLoss,
                        invalidation.Behaviour, invalidation.SupportingEvidence })));
            var sampleMinute = new DateTimeOffset(observedAt.Year, observedAt.Month, observedAt.Day,
                observedAt.Hour, observedAt.Minute,
                0, TimeSpan.Zero);
            var sampleOutcome = $"PositionSample:{position.Id:N}:{sampleMinute:yyyyMMddHHmm}";
            var recordSample = !protectionOnly && !await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                value.Market == market.Code && value.Outcome == sampleOutcome, cancellationToken);
            if (recordSample)
            {
                var livePnl = (position.Direction == Direction.Buy
                    ? price - position.EntryPrice : position.EntryPrice - price) *
                    position.RemainingQuantity + position.RealisedPnl;
                var peakFavourable = position.Direction == Direction.Buy
                    ? favourableExtreme - position.EntryPrice
                    : position.EntryPrice - favourableExtreme;
                var favourableR = initialRisk <= 0m ? 0m : Math.Max(0m, peakFavourable / initialRisk);
                var initialStop = position.Direction == Direction.Buy
                    ? position.EntryPrice - initialRisk : position.EntryPrice + initialRisk;
                decimal? netBreakEvenStop = null;
                var protectionStage = position.StopLoss == previousStop ? "Unchanged"
                    : position.StopLoss == position.EntryPrice ? "BreakEven"
                    : favourableR >= options.Value.BreakEvenTriggerRiskMultiple +
                                      options.Value.TrailingStopRiskMultiple ? "Trailing"
                    : "ProfitLocked";
                if (market.Code is "sensex")
                {
                    var estimatedCosts = PaperTradingCostModel.CalculateOptionCharges([
                        new(PaperOptionTransactionSide.Buy, position.EntryPrice, position.RemainingQuantity),
                        new(PaperOptionTransactionSide.Sell, Math.Max(.05m, position.StopLoss), position.RemainingQuantity)
                    ], market.Exchange).Total;
                    netBreakEvenStop = PaperProtectiveStopPolicy.ProtectNetProfit(position.Direction,
                        position.EntryPrice, position.EntryPrice, position.RemainingQuantity, estimatedCosts);
                    protectionStage = PaperProtectiveStopPolicy.ProtectionStage(position.Direction,
                        position.EntryPrice, initialStop, position.StopLoss, netBreakEvenStop.Value,
                        !differentiatedRunner && favourableR >= exitPlan.BreakEvenTriggerR + exitPlan.TrailDistanceR);
                }
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                    position.UnderlyingInstrumentId, sampleMinute, sampleOutcome, 0m,
                    JsonSerializer.Serialize(new { positionId = position.Id, price,
                        initialStop, netBreakEvenStop,
                        profitLockTriggerR = exitPlan.ProfitLockTriggerR,
                        earlyLockTriggerR = PaperProtectiveStopPolicy.EarlyLockTriggerR,
                        profitLockArmed = protectionStage is "ProfitLocked" or "Trailing",
                        stopChanged = position.StopLoss != previousStop,
                        previousStop, stop = position.StopLoss, position.Target,
                        livePnl, favourableR, protectionStage, differentiatedRunner, observedAtUtc = observedAt })));
            }
            var stopHit = position.Direction == Direction.Buy ? price <= position.StopLoss : price >= position.StopLoss;
            var targetHit = position.Direction == Direction.Buy ? price >= position.Target : price <= position.Target;
            // A breached stop takes precedence over continuation and partial exits.
            var continuationConfirmed = !protectionOnly && !manualExitRequested && !forced &&
                                        !stopHit && !reversalExit && !reversalProtection &&
                                        targetHit && options.Value.TargetExtensionEnabled &&
                                        DifferentiatedRunnerPolicy.AllowsTargetExtension(
                                            MarketOptionPositionPolicy.AllowsTargetExtension(position.Strategy),
                                            options.Value.DifferentiatedRunnerEnabled && invalidation.RunnerStructureIntact) &&
                                        (differentiatedRunner || await HasContinuationStructureAsync(db, position.UnderlyingInstrumentId,
                                            expectedUnderlyingDirection, cancellationToken));
            var failedSetup = false;
            var failedAssessment = new FailedSetupExitDecision(false, initialRisk <= 0m ? 0m :
                Math.Max(0m, (position.EntryPrice - price) / initialRisk),
                ["Not a weak adverse entry, or manual/stop/reversal exit already takes priority."]);
            if (!protectionOnly && !forced && market.ExecuteOptions && !manualExitRequested && !stopHit && !reversalExit &&
                FailedSetupExitPolicy.IsAdverseCandidate(position.EntryPrice, price,
                    initialRisk, favourableExtreme, position.OpenedAtUtc, observedAt))
            {
                var latestUnderlying = await db.MarketObservations.AsNoTracking()
                    .Where(value => value.InstrumentId == position.UnderlyingInstrumentId &&
                                    value.Source == PaperDataSource.Of(gateway, market.Code))
                    .OrderByDescending(value => value.ReceivedAtUtc)
                    .FirstOrDefaultAsync(cancellationToken);
                failedAssessment = failedAssessment with { Reasons = ["Fresh underlying observation unavailable."] };
                if (latestUnderlying is not null && latestUnderlying.ReceivedAtUtc <= observedAt &&
                    observedAt - latestUnderlying.ReceivedAtUtc <=
                    TimeSpan.FromSeconds(marketOptions.Value.MaximumAgeSeconds))
                {
                    var intervalSeconds = marketOptions.Value.CandleIntervalSeconds;
                    var sessionStart = new DateTimeOffset(india.Date, india.Offset).ToUniversalTime();
                    var recentCandles = await db.Candles.AsNoTracking()
                        .Where(value => value.InstrumentId == position.UnderlyingInstrumentId &&
                                        value.Source == PaperDataSource.Of(gateway, market.Code) && value.IntervalSeconds == intervalSeconds &&
                                        value.OpenTimeUtc >= sessionStart)
                        .OrderByDescending(value => value.OpenTimeUtc).Take(30)
                        .OrderBy(value => value.OpenTimeUtc).ToListAsync(cancellationToken);
                    var completedBars = recentCandles
                        // The captured native rows retain provider and receipt context.
                        .Where(value => value.OpenTimeUtc.AddSeconds(value.IntervalSeconds) <= observedAt)
                        .Select(value => new StrategyPriceBar(value.OpenTimeUtc,
                            value.Open, value.High, value.Low, value.Close)).ToArray();
                    var failedDecision = FailedSetupExitPolicy.EvaluateForMarket(market.Code,
                        position.Strategy, expectedUnderlyingDirection,
                        position.EntryPrice, price, initialRisk, favourableExtreme,
                        position.OpenedAtUtc, observedAt, latestUnderlying.Price, latestUnderlying.ReceivedAtUtc,
                        completedBars, intervalSeconds, marketOptions.Value.MaximumAgeSeconds);
                    failedAssessment = failedDecision;
                    failedSetup = failedDecision.ShouldExit;
                    if (failedSetup)
                        db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                            position.UnderlyingInstrumentId, observedAt,
                            $"FailedSetupExit:{position.Id:N}", 0m,
                            FailedSetupExitAudit.Serialize(position.Id, price,
                                latestUnderlying.Price, failedDecision)));
                }
            }
            // Sample negative decisions too, at the existing once-per-minute cadence.
            // This distinguishes insufficient reversal evidence from missing/stale data.
            if (recordSample && market.Code is "sensex")
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                    position.UnderlyingInstrumentId, observedAt,
                    $"ExitAssessment:{position.Id:N}:{sampleMinute:yyyyMMddHHmm}", 0m,
                    JsonSerializer.Serialize(new { positionId = position.Id, price, initialRisk,
                        favourableExtreme, stopHit, reversalExit, manualExitRequested,
                        invalidation.ShouldExit, invalidation.Behaviour, invalidation.SupportingEvidence,
                        failedSetup = failedAssessment, observedAtUtc = observedAt })));
            var positionDecision = MarketOptionPositionPolicy.Decide(position.Direction,
                price, position.EntryPrice, position.StopLoss, position.Target, initialRisk,
                position.RemainingQuantity, instrument.LotSize, exitPlan, manualExitRequested,
                reversalExit, failedSetup, continuationConfirmed, forced,
                !protectionOnly && market.ExecuteOptions && options.Value.PartialProfitEnabled,
                position.PartialExitQuantity != 0);
            if (positionDecision.PartialQuantity > 0)
            {
                var partialQuantity = positionDecision.PartialQuantity;
                var partialCosts = PaperTradingCostModel.CalculateOptionCharges([
                    new(PaperOptionTransactionSide.Buy, position.EntryPrice, partialQuantity),
                    new(PaperOptionTransactionSide.Sell, price, partialQuantity)], market.Exchange).Total;
                position.TakePartial(price, partialQuantity, partialCosts, observedAt);
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                    position.UnderlyingInstrumentId, observedAt, $"PartialProfit:{position.Id:N}", 0m,
                    JsonSerializer.Serialize(new { positionId = position.Id, price, partialQuantity,
                        remainingQuantity = position.RemainingQuantity, partialCosts,
                        triggerR = exitPlan.PartialProfitR, regime = positionRegime.ToString() })));
            }
            if (position.StopLoss != previousStop || positionDecision.PartialQuantity > 0)
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                    position.UnderlyingInstrumentId, observedAt,
                    $"TrailingStop:{position.Id:N}", 0m, JsonSerializer.Serialize(new
                    { positionId = position.Id, previousStop, newStop = position.StopLoss, price,
                        remainingQuantity = position.RemainingQuantity, observedAtUtc = observedAt })));
            if (positionDecision.ExitReason is { } exitReason)
            {
                var costs = market.ExecuteOptions
                    ? PaperTradingCostModel.CalculateOptionCharges([
                        new(PaperOptionTransactionSide.Buy, position.EntryPrice, position.RemainingQuantity),
                        new(PaperOptionTransactionSide.Sell, price, position.RemainingQuantity)], market.Exchange).Total
                    : decimal.Round((position.EntryPrice + price) * position.RemainingQuantity * 0.0005m, 2);
                position.Close(price, costs, exitReason, observedAt);
                favourablePriceByPosition.TryRemove(position.Id, out _);
                var grossPnl = position.RealisedPnl + position.CostsPaid;
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                    position.UnderlyingInstrumentId, observedAt, $"PositionClosed:{position.Id:N}", 0m,
                    JsonSerializer.Serialize(new { positionId = position.Id, exitPrice = price,
                        exitReason = position.Status, grossPnl, costs, netPnl = position.RealisedPnl,
                        targetContinuation = new { enabled = options.Value.TargetExtensionEnabled,
                            strategyEligible = MarketOptionPositionPolicy.AllowsTargetExtension(position.Strategy),
                            stopHit, reversalExit, reversalProtection, allowed = continuationConfirmed },
                        closedAtUtc = observedAt })));
            }
        }
        if (active.Count > 0)
        {
            var changed = active.Any(p =>
            {
                var entry = db.Entry(p);
                return entry.Property(x => x.StopLoss).IsModified ||
                    entry.Property(x => x.RemainingQuantity).IsModified ||
                    entry.Property(x => x.Status).IsModified;
            });
            await db.SaveChangesAsync(cancellationToken);
            if (changed) liveWakeSignal.Notify();
        }
    }

    internal static (bool ShouldExit, bool ProtectProfit, decimal Stop) ConfirmedReversalResponse(
        TradingMarketDefinition market, UnderlyingTrendInvalidationResult invalidation,
        Direction optionDirection, decimal entry, decimal current, decimal existingStop,
        bool protectProfitable, decimal lockFraction, decimal tickSize = .05m) =>
        MarketOptionPositionPolicy.Reversal(market.Code, invalidation, optionDirection,
            entry, current, existingStop, protectProfitable, lockFraction, tickSize);

    private async Task CaptureExitResearchAsync(TradingDbContext db, TradingMarketDefinition market,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var closed = await db.MarketPaperPositions.AsNoTracking().Where(value =>
                value.Market == market.Code && value.ClosedAtUtc != null &&
                value.ClosedAtUtc >= now.AddMinutes(-70))
            .ToListAsync(cancellationToken);
        foreach (var position in closed)
        {
            foreach (var horizon in PaperResearchCadence.PostExitHorizonMinutes)
            {
                var scheduled = position.ClosedAtUtc!.Value.AddMinutes(horizon);
                if (now < scheduled || now > scheduled.AddMinutes(5)) continue;
                var outcome = $"PostExit{horizon}:{position.Id:N}";
                if (await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                        value.Market == market.Code && value.Outcome == outcome, cancellationToken)) continue;
                var instrument = await db.Instruments.AsNoTracking().FirstOrDefaultAsync(value =>
                    value.Id == position.ExecutionInstrumentId, cancellationToken);
                if (instrument is null) continue;
                GrowwQuote quote;
                try
                {
                    quote = await gateway.GetQuoteAsync(new(market.Exchange, market.ExecutionSegment,
                        instrument.TradingSymbol), cancellationToken);
                }
                catch (GrowwApiException) { continue; }
                if (quote.LastPrice <= 0) continue;
                var hypotheticalPnl = (position.Direction == Direction.Buy
                    ? quote.LastPrice - position.EntryPrice : position.EntryPrice - quote.LastPrice) * position.Quantity;
                var incrementalAfterExit = (position.Direction == Direction.Buy
                    ? quote.LastPrice - position.CurrentPrice : position.CurrentPrice - quote.LastPrice) * position.Quantity;
                db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code,
                    position.UnderlyingInstrumentId, scheduled, outcome, 0m,
                    JsonSerializer.Serialize(new { positionId = position.Id, horizonMinutes = horizon,
                        observedPrice = quote.LastPrice, hypotheticalPnl, incrementalAfterExit,
                        scheduledAtUtc = scheduled, observedAtUtc = timeProvider.GetUtcNow() })));
                await db.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private async Task<bool> HasContinuationStructureAsync(TradingDbContext db, Guid underlyingInstrumentId,
        Direction direction, CancellationToken cancellationToken)
    {
        var observedAt = timeProvider.GetUtcNow();
        var latestUnderlyingAt = await db.MarketObservations.AsNoTracking()
            .Where(value => value.InstrumentId == underlyingInstrumentId && value.Source == PaperDataSource.Of(gateway, underlyingInstrumentId))
            .OrderByDescending(value => value.ReceivedAtUtc)
            .Select(value => (DateTimeOffset?)value.ReceivedAtUtc).FirstOrDefaultAsync(cancellationToken);
        var interval = marketOptions.Value.CandleIntervalSeconds;
        var completedBefore = observedAt.AddSeconds(-interval);
        var candles = await db.Candles.AsNoTracking()
            .Where(value => value.InstrumentId == underlyingInstrumentId &&
                            value.IntervalSeconds == interval && value.OpenTimeUtc <= completedBefore &&
                            value.Source == PaperDataSource.Of(gateway, underlyingInstrumentId))
            .OrderByDescending(value => value.OpenTimeUtc)
            .Take(21)
            .OrderBy(value => value.OpenTimeUtc)
            .ToListAsync(cancellationToken);
        return MarketOptionPositionPolicy.FreshContinuation(candles.Select(value =>
            new StrategyPriceBar(value.OpenTimeUtc, value.Open, value.High,
                value.Low, value.Close)).ToArray(), direction, observedAt, latestUnderlyingAt,
            interval, marketOptions.Value.MaximumAgeSeconds);
    }

    private async Task<UnderlyingTrendInvalidationResult> EvaluateUnderlyingInvalidationAsync(
        TradingDbContext db, Guid underlyingInstrumentId, Direction originalDirection,
        DateTimeOffset openedAtUtc, DateTimeOffset observedAtUtc,
        CancellationToken cancellationToken)
    {
        var latestUnderlyingAtUtc = await db.MarketObservations.AsNoTracking()
            .Where(value => value.InstrumentId == underlyingInstrumentId && value.Source == PaperDataSource.Of(gateway, underlyingInstrumentId))
            .OrderByDescending(value => value.ReceivedAtUtc)
            .Select(value => (DateTimeOffset?)value.ReceivedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (latestUnderlyingAtUtc is null || latestUnderlyingAtUtc > observedAtUtc ||
            observedAtUtc - latestUnderlyingAtUtc >
                TimeSpan.FromSeconds(marketOptions.Value.MaximumAgeSeconds))
            return new(false, 0m, ["Fresh underlying data is unavailable; reversal exits fail closed."]);

        var interval = marketOptions.Value.CandleIntervalSeconds;
        var india = TimeZoneInfo.ConvertTime(observedAtUtc, IndiaTimeZone);
        var sessionStartUtc = new DateTimeOffset(india.Date, india.Offset).ToUniversalTime();
        var candles = await db.Candles.AsNoTracking()
            .Where(value => value.InstrumentId == underlyingInstrumentId &&
                            value.IntervalSeconds == interval && value.Source == PaperDataSource.Of(gateway, underlyingInstrumentId) &&
                            value.OpenTimeUtc >= sessionStartUtc &&
                            value.OpenTimeUtc <= observedAtUtc.AddSeconds(-interval))
            .OrderByDescending(value => value.OpenTimeUtc)
            .Take(30)
            .OrderBy(value => value.OpenTimeUtc)
            .ToListAsync(cancellationToken);
        var bars = candles.Select(value => new StrategyPriceBar(value.OpenTimeUtc,
            // Reuse the actual query result; never fetch a different provider for replay.
            value.Open, value.High, value.Low, value.Close)).ToArray();
        return MarketOptionPositionPolicy.Invalidation(bars, originalDirection,
            openedAtUtc, observedAtUtc, interval, marketOptions.Value.MaximumAgeSeconds,
            options.Value.MinimumReversalStructureStrength,
            options.Value.RequiredReversalEvidenceCount);
    }

    private static MarketDecision Evaluate(IReadOnlyList<Candle> candles)
    {
        var result = IndexMomentumBreakoutPolicy.Evaluate(candles);
        return new(result.Direction, result.Confidence, "Index momentum breakout", result.Reasons);
    }

    private static MarketDecision EvaluateNaturalGas(IReadOnlyList<Candle> candles)
    {
        var closes = candles.Select(value => value.Close).ToArray();
        var fast = TechnicalIndicators.ExponentialMovingAverage(closes, 9);
        var slow = TechnicalIndicators.ExponentialMovingAverage(closes, 21);
        var latest = candles[^1];
        var prior = candles.TakeLast(9).SkipLast(1).ToArray();
        var atr = AverageTrueRange(candles.TakeLast(15).ToArray());
        var impulse = Math.Abs(latest.Close - latest.Open) >= atr * 0.60m;
        var bullish = fast > slow && latest.Close > prior.Max(value => value.High) &&
                      latest.Close > latest.Open && impulse;
        var bearish = fast < slow && latest.Close < prior.Min(value => value.Low) &&
                      latest.Close < latest.Open && impulse;
        var separation = Math.Abs(fast - slow) / latest.Close;
        var confidence = Math.Min(0.90m, 0.55m + separation * 100m);
        if (bullish) return new(Direction.Buy, confidence, "Natural Gas Mini positional breakout",
            ["EMA 9 is above EMA 21.", "Close confirmed above eight-candle structure.",
             "Breakout candle has at least 0.60 ATR directional range."]);
        if (bearish) return new(Direction.Sell, confidence, "Natural Gas Mini positional breakout",
            ["EMA 9 is below EMA 21.", "Close confirmed below eight-candle structure.",
             "Breakout candle has at least 0.60 ATR directional range."]);
        return new(null, confidence, "Natural Gas Mini positional breakout",
            ["No confirmed EMA-aligned eight-candle positional breakout."]);
    }

    internal static async Task<Instrument?> FindUnderlyingAsync(TradingDbContext db, TradingMarketDefinition market,
        DateOnly today, CancellationToken cancellationToken)
    {
        var query = EfTradingWorkspaceReader.ScopeInstrumentQuery(db.Instruments.AsNoTracking(), market);
        return market.InstrumentType == InstrumentType.Index
            ? await query.FirstOrDefaultAsync(value => value.TradingSymbol == market.UnderlyingSymbol,
                cancellationToken)
            : await query.Where(value => value.TradingSymbol.StartsWith(market.UnderlyingSymbol) &&
                                         value.ExpiryDate >= today)
                .OrderBy(value => value.ExpiryDate).ThenBy(value => value.TradingSymbol)
                .FirstOrDefaultAsync(cancellationToken);
    }

    private static async Task<Instrument?> SelectExecutionInstrumentAsync(TradingDbContext db,
        TradingMarketDefinition market, Direction direction, decimal price, DateOnly today,
        int preferredInTheMoneySteps, CancellationToken cancellationToken)
    {
        if (!market.ExecuteOptions)
            return await db.Instruments.AsNoTracking().Where(value => value.Exchange == market.Exchange &&
                    value.Type == InstrumentType.Future && value.TradingSymbol.StartsWith(market.ExecutionUnderlying) &&
                    value.ExpiryDate >= today && value.IsActive)
                .OrderBy(value => value.ExpiryDate).FirstOrDefaultAsync(cancellationToken);
        {
            var candidates = await db.Instruments.AsNoTracking().Where(value => value.IsActive &&
                value.Exchange == market.Exchange && value.Segment == InstrumentSegment.FuturesAndOptions &&
                value.TradingSymbol.StartsWith(market.ExecutionUnderlying) && value.ExpiryDate >= today &&
                value.ExpiryDate <= today.AddDays(45) && value.StrikePrice != null &&
                (value.Type == InstrumentType.CallOption || value.Type == InstrumentType.PutOption)).ToArrayAsync(cancellationToken);
            var selected = RegularOptionContractSelector.Select(candidates.Select(value =>
                new NiftyOptionContractCandidate(value.Id, value.TradingSymbol, value.Type,
                    value.ExpiryDate!.Value, value.StrikePrice!.Value, value.LotSize, value.TickSize)).ToArray(),
                market.ExecutionUnderlying, today, direction, price, preferredInTheMoneySteps);
            return selected is null ? null : candidates.Single(value => value.Id == selected.InstrumentId);
        }
    }

    internal static DateOnly RegularExecutionSearchDate(TradingMarketDefinition market,
        DateOnly sessionDate, DateOnly? selectedExpiry) =>
        market == TradingMarketCatalog.Sensex && selectedExpiry == sessionDate
            ? sessionDate.AddDays(1) : sessionDate;

    private static async Task<bool> HasActiveNiftyExposureAsync(TradingDbContext db,
        Direction direction, DateTimeOffset sessionStartUtc, CancellationToken cancellationToken)
    {
        var signalIds = await (from signal in db.Signals.AsNoTracking()
            join instrument in db.Instruments.AsNoTracking() on signal.InstrumentId equals instrument.Id
            where signal.MarketDataTimestampUtc >= sessionStartUtc && signal.Direction == direction &&
                  instrument.Exchange == "NSE" && instrument.TradingSymbol == "NIFTY"
            select signal.Id).ToListAsync(cancellationToken);
        if (signalIds.Count == 0) return false;
        var entryReferences = signalIds.Select(value => $"{value:N}-ENTRY").ToArray();
        var exitReferences = signalIds.Select(value => $"{value:N}-EXIT").ToArray();
        var filledEntries = await db.Orders.AsNoTracking().Where(value =>
                entryReferences.Contains(value.ClientReference) && value.State == OrderState.Filled)
            .Select(value => value.ClientReference).ToListAsync(cancellationToken);
        if (filledEntries.Count == 0) return false;
        var filledExits = await db.Orders.AsNoTracking().Where(value =>
                exitReferences.Contains(value.ClientReference) && value.State == OrderState.Filled)
            .Select(value => value.ClientReference).ToListAsync(cancellationToken);
        var exitedIds = filledExits.Select(value => value[..^"-EXIT".Length])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return filledEntries.Any(value => !exitedIds.Contains(value[..^"-ENTRY".Length]));
    }

    private static async Task AuditIfDueAsync(TradingDbContext db, TradingMarketDefinition market, Guid instrumentId,
        DateTimeOffset candleTime, MarketDecision decision, CancellationToken cancellationToken)
    {
        if (await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value => value.Market == market.Code &&
            value.UnderlyingInstrumentId == instrumentId && value.Outcome == "NoSignal" &&
            value.CandleTimeUtc == candleTime, cancellationToken)) return;
        await AddAuditAsync(db, market, instrumentId, candleTime, "NoSignal", decision.Confidence,
            decision.Reasons, cancellationToken);
    }

    private static async Task AddAuditAsync(TradingDbContext db, TradingMarketDefinition market, Guid instrumentId,
        DateTimeOffset candleTime, string outcome, decimal confidence, IReadOnlyList<string> reasons,
        CancellationToken cancellationToken)
    {
        db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market.Code, instrumentId, candleTime,
            outcome, confidence, JsonSerializer.Serialize(reasons)));
        await db.SaveChangesAsync(cancellationToken);
    }

    private static decimal RoundToTick(decimal value, decimal tick) =>
        Math.Max(tick, Math.Round(value / tick, MidpointRounding.AwayFromZero) * tick);
    private static decimal AverageTrueRange(Candle[] candles)
    {
        if (candles.Length < 2) throw new ArgumentException("At least two candles are required.", nameof(candles));
        var ranges = new List<decimal>(candles.Length - 1);
        for (var index = 1; index < candles.Length; index++)
            ranges.Add(Math.Max(candles[index].High - candles[index].Low,
                Math.Max(Math.Abs(candles[index].High - candles[index - 1].Close),
                    Math.Abs(candles[index].Low - candles[index - 1].Close))));
        return ranges.Average();
    }
    private static TimeZoneInfo FindIndiaTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
    }
    private sealed record MarketDecision(Direction? Direction, decimal Confidence, string Strategy,
        IReadOnlyList<string> Reasons);
    [LoggerMessage(Level = LogLevel.Error, Message = "{Market} paper automation cycle failed.")]
    private static partial void LogCycleFailed(ILogger logger, string market, Exception exception);
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Market} entry evaluation took {ElapsedMs} ms; longest stage {Stage}. Other market entry lanes remain independent.")]
    private static partial void LogSlowEntryCycle(ILogger logger, string market, string stage, long elapsedMs);
    [LoggerMessage(Level = LogLevel.Error,
        Message = "Paper position {PositionId} for {Market} references missing execution instrument {InstrumentId}; management was skipped.")]
    private static partial void LogMissingExecutionInstrument(
        ILogger logger, string market, Guid positionId, Guid instrumentId);
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Skipping {Market} position {PositionId}: quote unavailable for {TradingSymbol}.")]
    private static partial void LogPositionQuoteUnavailable(ILogger logger, string market,
        Guid positionId, string tradingSymbol, Exception exception);
}
