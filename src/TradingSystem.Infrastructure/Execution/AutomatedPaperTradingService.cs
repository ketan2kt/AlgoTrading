using System.Text.Json;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TradingSystem.Application.Auditing;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Regime;
using TradingSystem.Application.Risk;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomatedPaperTradingService(
    IServiceScopeFactory scopeFactory,
    IBrokerGateway broker,
    IPaperBrokerControl paperControl,
    PaperAutomationState state,
    IOptions<AutomatedPaperTradingOptions> options,
    IOptions<MarketDataOptions> marketOptions,
    TimeProvider timeProvider,
    TradingEngineEvidenceRecorder evidenceRecorder,
    ILogger<AutomatedPaperTradingService> logger,
    PaperDataSource? paperDataSource = null, PositionLifecycleGate? lifecycle = null,
    ProtectionQuoteCache? protectionQuotes = null, PeerTurnVolumeCache? peerVolumes = null,
    NiftyDecisionFeed? decisionFeed = null, LiveExecutionWakeSignal? liveWake = null) : BackgroundService
{
    private readonly PositionLifecycleGate lifecycleGate = lifecycle ?? new();
    private string DataSource => paperDataSource?.Source ?? "Groww";
    private static readonly TimeZoneInfo IndiaTimeZone = FindIndiaTimeZone();
    private DateTimeOffset? lastEvaluatedCandleUtc;
    private readonly CandleClaimRecovery candleRecovery = new();
    private readonly NiftyPendingInputs pendingInputs = new();
    private readonly EngineCycleTiming cycleTiming = new(TimeProvider.System);
    private Dictionary<string, object?> cycleInputs = [];
    private readonly Dictionary<Guid, decimal> favourablePriceBySignal = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            state.Record("Disabled", false, "Automated paper trading is disabled by server configuration.");
            await RecordCycleEvidenceAsync("Startup", stoppingToken);
            return;
        }

        if (broker.Mode != TradingMode.Paper)
            throw new InvalidOperationException("Automated paper trading can run only in Paper mode.");

        try
        {
            await Task.WhenAll(RunTradingLoopAsync(stoppingToken), RunExitResearchLoopAsync(stoppingToken),
                RunReadinessLoopAsync(stoppingToken));
        }
        finally
        {
            if (forecastWarm is { } warm) await warm.Work;
        }
    }

    private async Task RunExitResearchLoopAsync(CancellationToken token)
    {
        // Follow-up prices for CLOSED trades must never hold open a trading
        // scope or delay position management, even when a broker is slow.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), timeProvider);
        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await CaptureExitResearchAsync(scope.ServiceProvider,
                    scope.ServiceProvider.GetRequiredService<TradingDbContext>(), token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                LogExitResearchCaptureFailed(logger, ex);
            }
        }
    }

    private async Task RunTradingLoopAsync(CancellationToken stoppingToken)
    {
        using var cadence = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.EvaluationIntervalSeconds), timeProvider);
        DateTimeOffset? lastSlowLog = null;
        Task<bool>? heartbeat = null;
        Task<bool>? signalReady = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var timer = Stopwatch.StartNew();
            cycleTiming.Start("Startup");
            try
            {
                await RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                var cause = exception.GetBaseException();
                var failureCode = cause is PostgresException postgres
                    ? $"{cause.GetType().Name}/{postgres.SqlState}"
                    : cause.GetType().Name;
                state.Record("Faulted", false,
                    $"Automation cycle failed ({failureCode}); new entries are blocked.");
                LogCycleFailed(logger, exception);
            }

            var evaluationMs = timer.ElapsedMilliseconds;
            // The normal heartbeat retains its evaluation phase.
            var lastPhase = cycleTiming.Current;
            cycleTiming.Enter("EvidencePersistence");
            await RecordCycleEvidenceAsync(lastPhase, stoppingToken);
            var now = timeProvider.GetUtcNow();
            if (timer.Elapsed >= TimeSpan.FromSeconds(5) &&
                (lastSlowLog is null || now - lastSlowLog >= TimeSpan.FromSeconds(20)))
            {
                lastSlowLog = now;
                var elapsedMs = timer.ElapsedMilliseconds;
                var slowest = cycleTiming.Slowest;
                LogEvaluationLatency(logger, slowest.Name, evaluationMs, elapsedMs - evaluationMs);
                evidenceRecorder.RecordSlowCycle("nifty", slowest.Name, elapsedMs, now, (long)slowest.Elapsed.TotalMilliseconds);
            }
            // Keep one outstanding wait per source. No parallel trading cycles,
            // no extra DB polling and no resetting the management heartbeat.
            heartbeat ??= cadence.WaitForNextTickAsync(stoppingToken).AsTask();
            if (decisionFeed != null)
            {
                signalReady ??= decisionFeed.WaitAsync(stoppingToken).AsTask();
                await Task.WhenAny(heartbeat, signalReady);
                if (signalReady.IsCompleted)
                {
                    if (!await signalReady) return;
                    signalReady = null;
                }
                if (!heartbeat.IsCompleted) continue;
            }
            if (!await heartbeat) return;
            heartbeat = null;
        }
    }

    private async Task RecordCycleEvidenceAsync(string cyclePhase, CancellationToken cancellationToken)
    {
        var snapshot = state.GetCurrent();
        var local = TimeZoneInfo.ConvertTime(snapshot.ObservedAtUtc, IndiaTimeZone);
        if (snapshot.Status != "Disabled" &&
            (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
             TimeOnly.FromDateTime(local.DateTime) < new TimeOnly(9, 15) ||
             TimeOnly.FromDateTime(local.DateTime) > new TimeOnly(15, 15))) return;
        await evidenceRecorder.RecordAsync("nifty", "regular", cyclePhase,
            snapshot.Status, cycleInputs.ContainsKey("closeToEvaluationMs")
                ? $"{snapshot.Message} Candle {cycleInputs["lastSpotCandleAtUtc"]:O}." : snapshot.Message, snapshot.ObservedAtUtc,
            new { inputs = cycleInputs, automation = snapshot }, cancellationToken);
    }

    internal sealed record NiftyRecheck(StrategySignal? Signal = null, Guid? Contract = null)
    {
        internal bool QuoteClaimed { get; init; }
        internal static bool Changed(bool routeChanged, NiftyDecisionFeed? feed, long? candles, long? spot) =>
            routeChanged || candles.HasValue && feed?.Current(candles.Value) != true ||
            spot.HasValue && feed?.Current(spot.Value) != true;

        internal static bool CanRetry(bool changed, bool timingPermitted, bool opportunityHeld, bool receiptExpired) =>
            changed && timingPermitted && opportunityHeld && !receiptExpired;

        internal static bool AlreadyDecided(IReadOnlyList<Signal> saved, DateTimeOffset close,
            NiftyRecheck? interrupted)
        {
            // A sealed quote retry is restricted to its own original signal and
            // contract. Other strategies may already have finished on this bar.
            if (interrupted is { QuoteClaimed: true, Signal: { } original, Contract: not null })
                return !saved.Any(value => value.Id == original.SignalId && value.MarketDataTimestampUtc == close);
            return saved.Any(value => value.MarketDataTimestampUtc == close &&
                value.Id != interrupted?.Signal?.SignalId);
        }

        internal bool Matches(StrategySignal next, Guid contract, DateTimeOffset at) =>
            Signal == null || Contract == contract && Signal.InstrumentId == next.InstrumentId &&
            Signal.MarketDataTimestampUtc == next.MarketDataTimestampUtc && Signal.Direction == next.Direction &&
            Signal.StrategyId == next.StrategyId && Signal.StrategyVersion == next.StrategyVersion &&
            at < Signal.ExpiresAtUtc && (Signal.Opportunity == null || at <= Signal.Opportunity.ExpiresAtUtc);
    }

    private Task RunCycleAsync(CancellationToken cancellationToken)
    {
        var handoff = new EntryFeedRecheck<NiftyRecheck>(timeProvider);
        return handoff.RunAsync(() => EvaluateCycleAsync(handoff, cancellationToken));
    }

    private sealed record CycleSettings(Guid Id, string? Stop, string? LossOverride);

    private static async Task<CycleSettings?> ReadCycleSettingsAsync(TradingDbContext db,
        LiveNiftyOptions live, CancellationToken token)
    {
        // One fresh, read-only statement. Bound pool waits and provider retries too;
        // the next serial wake can retry without moving the decision cursor.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var settings = db.ApplicationSettings.AsNoTracking().Where(s => s.Mode == TradingMode.Paper);
        return await db.Instruments.AsNoTracking().Where(value =>
            value.Exchange == live.Exchange && value.TradingSymbol == live.TradingSymbol &&
            value.Segment == InstrumentSegment.Cash && value.IsActive)
            .Select(value => new CycleSettings(value.Id,
                settings.Where(s => s.Key == "EmergencyKillSwitch").Select(s => s.ValueJson).FirstOrDefault(),
                settings.Where(s => s.Key == EfPaperDailyLossOverrideService.Key).Select(s => s.ValueJson).FirstOrDefault()))
            .SingleOrDefaultAsync(deadline.Token);
    }

    // Retry only the side-effect-free configuration read, in a fresh scope.
    // Never rewind the signal cursor, repeat a risk decision or retry an order.
    internal async Task<int?> ReadEntryLotsAsync(StrategySignal signal, CancellationToken token)
    {
        bool CanRecover()
        {
            var now = timeProvider.GetUtcNow();
            return now >= signal.MarketDataTimestampUtc && now < signal.ExpiresAtUtc &&
                now < signal.MarketDataTimestampUtc.AddSeconds(marketOptions.Value.CandleIntervalSeconds) &&
                (signal.Opportunity == null || now <= signal.Opportunity.ExpiresAtUtc);
        }

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt > 1 && !CanRecover()) return null;
            cycleInputs["lotReadAttempts"] = attempt;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var lots = await scope.ServiceProvider.GetRequiredService<ITradingLotConfigurationService>()
                    .GetAsync(deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (!TradingLotConfiguration.IsValid(lots.NiftyLots) || attempt > 1 && !CanRecover()) return null;
                return lots.NiftyLots;
            }
            catch (Exception exception) when (!token.IsCancellationRequested &&
                (exception is TimeoutException or OperationCanceledException or NpgsqlException { IsTransient: true } ||
                 exception is Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException
                     { InnerException: NpgsqlException { IsTransient: true } or TimeoutException }))
            {
                cycleInputs["lotReadFailure"] = exception.GetType().Name;
            }
        }
        return null;
    }

    private async Task EvaluateCycleAsync(EntryFeedRecheck<NiftyRecheck> handoff, CancellationToken cancellationToken)
    {
        cycleTiming.Enter("CycleScope");
        cycleInputs = [];
        if (handoff.Retry != null) cycleInputs["feedRecheck"] = true;
        cycleInputs["configuration"] = new
        {
            EntrySelectivityProfile = NiftyEntryTrialProfile.Version,
            EntryTimingVersion = FirstEntryTimingPolicy.Version,
            EntryChainVersion = EntryChainConsistencyPolicy.Version,
            CountertrendEntryVersion = NiftyCountertrendEntryPolicy.Version,
            SessionMoveVersion = SessionMoveQualityPolicy.Version,
            MorningEntryQualityVersion = NiftyMorningEntryQualityPolicy.Version,
            options.Value.Enabled, options.Value.MinimumSignalCandles,
            options.Value.MinimumFuturesConfirmationCandles,
            options.Value.EntryWindowStart, options.Value.EntryCutoff,
            marketOptions.Value.CandleIntervalSeconds,
            marketOptions.Value.MaximumAgeSeconds
        };
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var live = scope.ServiceProvider.GetRequiredService<IOptions<LiveNiftyOptions>>().Value;
        cycleTiming.Enter("InstrumentAndControls");
        CycleSettings? instrument;
        try { instrument = await ReadCycleSettingsAsync(db, live, cancellationToken); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            cycleInputs["instrumentAndControlsTimeout"] = true;
            state.Record("DataStale", false, "Nifty instrument and controls read timed out; retrying on next wake.");
            return;
        }
        if (instrument is null)
        {
            state.Record("Blocked", false, "Nifty instrument is not synchronised.");
            return;
        }
        cycleInputs["underlyingInstrumentId"] = instrument.Id;
        cycleTiming.Enter("SessionAndPortfolioRecovery");

        var now = timeProvider.GetUtcNow();
        var indiaNow = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        if (indiaNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            state.Record("MarketClosed", false, "Waiting for the next NSE weekday session.");
            return;
        }

        var sessionStart = ToUtc(indiaNow.Date, new TimeOnly(9, 15));
        var sessionEnd = ToUtc(indiaNow.Date, new TimeOnly(15, 30));
        var referenceLoader = now >= sessionStart.AddMinutes(-15) && now <= sessionEnd
            ? scope.ServiceProvider.GetService<PeerTurnSessionRanges>() : null;
        var peerRanges = referenceLoader?.Get(sessionStart);
        if (referenceLoader?.Status(sessionStart) is { } coverage)
            cycleInputs["peerReference"] = new { coverage.Stage, coverage.NiftyDays, coverage.SensexDays,
                count = coverage.Shared.Length, ready = peerRanges != null, dates = coverage.Shared };
        var momentumHistory = now >= sessionStart.AddMinutes(-15) && now <= sessionEnd
            ? scope.ServiceProvider.GetService<NiftyMomentumHistory>()?.Get(sessionStart, instrument.Id) : null;
        // Recovery must include unresolved positions opened on an earlier session. Limiting this
        // query to today would orphan any explicitly approved carry-forward paper position.
        var recoveryStart = sessionStart.AddDays(-options.Value.PositionRecoveryLookbackDays);
        var recoverySignals = await LoadSessionSignalsAsync(db, instrument.Id, recoveryStart, sessionEnd,
            cancellationToken);
        var killSwitch = instrument.Stop;
        var killSwitchActive = bool.TryParse(killSwitch, out var active) && active;
        cycleInputs["killSwitchActive"] = killSwitchActive;
        var dailyLossOverrideJson = instrument.LossOverride;
        var dailyLossLimitOverridden = !options.Value.EnforceDailyLossLimit ||
            EfPaperDailyLossOverrideService.IsActiveForDate(
                dailyLossOverrideJson, DateOnly.FromDateTime(indiaNow.Date));
        var tradeState = await RebuildTradeStateAsync(db, recoverySignals, sessionStart, sessionEnd,
            cancellationToken);
        cycleTiming.Enter("PaperReconciliation");
        var reconciliation = await broker.ReconcileAsync(
            tradeState.OpenPositions.Select(open => new ExpectedBrokerPosition(open.Entry.InstrumentId,
                open.Entry.Direction, open.RemainingQuantity)).ToArray(), cancellationToken);
        if (!reconciliation.TradingPermitted)
        {
            RecordPortfolioRisk(state, tradeState, options.Value.MaximumDailyLoss, false);
            state.Record("ReconciliationRequired", false,
                $"Paper position mismatch: {string.Join(" ", reconciliation.Mismatches)}",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        cycleTiming.Enter("SpotSnapshot");
        var selectedSource = DataSource;
        var latest = await db.MarketObservations.AsNoTracking()
            .Where(value => value.InstrumentId == instrument.Id && value.Source == selectedSource)
            .OrderByDescending(value => value.SourceTimestampUtc)
            .Select(o => new NiftyDecisionFeed.Spot(o.SourceTimestampUtc, o.ReceivedAtUtc, o.Price))
            .FirstOrDefaultAsync(cancellationToken);
        now = timeProvider.GetUtcNow();
        indiaNow = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        var maxAge = TimeSpan.FromSeconds(marketOptions.Value.MaximumAgeSeconds);
        var end = NiftyClosedMinuteRefresh.CloseAt(now);
        if (decisionFeed != null && paperDataSource != null && tradeState.OpenPositions.Count == 0 &&
            !killSwitchActive && marketOptions.Value.CandleIntervalSeconds == 60 &&
            lastEvaluatedCandleUtc != end.AddMinutes(-1) &&
            await decisionFeed.HandoffAsync(false, selectedSource, end, cancellationToken))
        {
            selectedSource = DataSource;
            now = timeProvider.GetUtcNow();
            indiaNow = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
            latest = null;
            cycleInputs["minuteHandoff"] = selectedSource;
        }
        // A stale primary can still be returning HTTP 200. Only promote an
        // independently warmed backup with BOTH confirmed native closes. Do
        // not switch a position's management feed or change the order broker.
        else if (selectedSource == "Groww" && tradeState.OpenPositions.Count == 0 &&
            (latest == null || now - latest.ReceivedAtUtc > maxAge) && !killSwitchActive &&
            decisionFeed?.For("Groww").ReadSpot(now) == null &&
            paperDataSource != null && decisionFeed?.BackupReady(now) == true)
        {
            await paperDataSource.UseBackupAsync(cancellationToken);
            selectedSource = DataSource;
            now = timeProvider.GetUtcNow();
            indiaNow = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
            latest = null;
            cycleInputs["stalePrimaryFailover"] = true;
        }
        var entryFeed = decisionFeed?.For(selectedSource);
        var staleObservation = latest == null || now - latest.ReceivedAtUtc > maxAge;
        var streamedSpot = tradeState.OpenPositions.Count == 0 ? entryFeed?.ReadSpot(now) : null;
        if (entryFeed != null && streamedSpot == null && staleObservation && !killSwitchActive &&
            tradeState.OpenPositions.Count == 0 && now >= sessionStart && now < sessionEnd)
        {
            var began = now;
            streamedSpot = await entryFeed.RecoverSpotAsync(end, cancellationToken);
            now = timeProvider.GetUtcNow();
            indiaNow = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
            cycleInputs["spotWaitMs"] = (long)(now - began).TotalMilliseconds;
            if (selectedSource != DataSource || end != NiftyClosedMinuteRefresh.CloseAt(now))
            {
                cycleInputs["spotWaitChanged"] = true;
                state.Record("Scanning", true, "Nifty source or minute changed; rechecking current inputs.",
                    tradeState.TradesToday, tradeState.RealisedPnl);
                return;
            }
        }
        if (streamedSpot != null && (latest == null || streamedSpot.SourceTimestampUtc > latest.SourceTimestampUtc))
        {
            latest = streamedSpot;
            cycleInputs["streamSpot"] = true;
        }
        var fresh = latest is not null && latest.ReceivedAtUtc <= now && now - latest.ReceivedAtUtc <= maxAge;
        cycleInputs["spotProvider"] = selectedSource;
        cycleInputs["spotSourceAtUtc"] = latest?.SourceTimestampUtc;
        cycleInputs["spotReceivedAtUtc"] = latest?.ReceivedAtUtc;
        cycleInputs["maximumQuoteAgeSeconds"] = marketOptions.Value.MaximumAgeSeconds;
        cycleInputs["spotFresh"] = fresh;
        cycleTiming.Enter("PositionManagement");

        state.SynchronizeActivePositions(tradeState.OpenPositions.Select(value => value.Signal.SignalId));

        var openPositionMonitoringFailed = false;
        if (tradeState.OpenPositions.Count > 0)
        {
            foreach (var open in tradeState.OpenPositions)
            {
                cycleTiming.Enter("PositionInstrument");
                var optionInstrument = await db.Instruments.AsNoTracking()
                    .SingleOrDefaultAsync(value => value.Id == open.Entry.InstrumentId,
                        cancellationToken);
                if (optionInstrument is null)
                {
                    state.Record("PositionUnmonitored", false,
                        "An open paper option position exists but its instrument metadata is unavailable.",
                        tradeState.TradesToday, tradeState.RealisedPnl, 0m,
                        open.Signal.SignalId, open.Entry.Direction.ToString(),
                        open.Entry.FilledQuantity, open.Entry.AverageFillPrice,
                        open.StopLoss, open.Target);
                    return;
                }
                if (optionInstrument.Type is not (InstrumentType.CallOption or InstrumentType.PutOption))
                {
                    state.Record("ReconciliationRequired", false,
                        "A legacy non-option paper position was detected. It will not be monitored or reused as a Nifty option trade.",
                        tradeState.TradesToday, tradeState.RealisedPnl, 0m,
                        open.Signal.SignalId, open.Entry.Direction.ToString(),
                        open.Entry.FilledQuantity, open.Entry.AverageFillPrice,
                        open.StopLoss, open.Target);
                    return;
                }

                GrowwQuote optionQuote;
                cycleTiming.Enter("PositionQuote");
                try
                {
                    var groww = PaperMarketDataGateway.Resolve(scope.ServiceProvider);
                    var quoteRequest = new GrowwQuoteRequest(optionInstrument.Exchange, "FNO", optionInstrument.TradingSymbol);
                    protectionQuotes?.WatchHeld("nifty", quoteRequest, timeProvider.GetUtcNow());
                    optionQuote = await EntryQuoteAcquisition.ReadHeldAsync(groww.GetQuoteAsync,
                        protectionQuotes, quoteRequest, timeProvider, open.Entry.UpdatedAtUtc, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    state.RecordPositionMark(open.Signal.SignalId, null, null, null, false);
                    LogPositionQuoteFailed(logger, optionInstrument.TradingSymbol, exception);
                    openPositionMonitoringFailed = true;
                    continue;
                }

                cycleTiming.Enter("PositionMark");
                // LTP is the position's market mark shown on the dashboard. The bid remains the
                // conservative executable value used for exits and protective-price evaluation.
                var displayPrice = optionQuote.LastPrice > 0
                    ? optionQuote.LastPrice
                    : optionQuote.BidPrice;
                var executablePrice = optionQuote.BidPrice is > 0
                    ? optionQuote.BidPrice.Value
                    : optionQuote.LastPrice;
                var optionFresh = displayPrice is > 0 && executablePrice > 0;
                var positionMultiplier = open.Entry.Direction == Direction.Buy ? 1m : -1m;
                var unrealised = displayPrice is > 0 && open.Entry.AverageFillPrice is { } entryPrice
                    ? (displayPrice.Value - entryPrice) * open.RemainingQuantity * positionMultiplier
                    : (decimal?)null;
                state.RecordPositionMark(open.Signal.SignalId, displayPrice, executablePrice,
                    unrealised, optionFresh);
                var monitoringBlocked = await ManageOpenPositionAsync(scope.ServiceProvider, tradeState,
                    open, executablePrice, indiaNow.TimeOfDay, optionFresh, fresh, killSwitchActive,
                    optionInstrument, instrument.Id, sessionStart, sessionEnd, cancellationToken);
                openPositionMonitoringFailed |= monitoringBlocked;
            }
        }

        if (openPositionMonitoringFailed)
        {
            RecordPortfolioRisk(state, tradeState, options.Value.MaximumDailyLoss, true);
            state.Record("PositionUnmonitored", false,
                "At least one active option quote is unavailable; all other positions remain monitored and new entries are blocked.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        // Dashboard counts are not an entry dependency. Reuse the actual spot
        // freshness and kill switch; never delay position management to count bars.
        UpdateReadiness(instrument.Id, sessionStart, sessionEnd, now, indiaNow, killSwitchActive, fresh);
        RecordPortfolioRisk(state, tradeState, options.Value.MaximumDailyLoss, true);
        cycleTiming.Enter("EntryPrerequisites");
        if (killSwitchActive)
        {
            state.Record("KillSwitch", false, "Emergency kill switch is active; new entries are blocked.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        if (!fresh)
        {
            state.Record("DataStale", false, $"Fresh {selectedSource} market data is required for new entries.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        var currentPrice = latest!.Price;

        var openingRangeEnd = ParseTime(options.Value.OpeningRangeEnd);
        var entryWindowStart = ParseTime(options.Value.EntryWindowStart);
        var entryCutoff = ParseTime(options.Value.EntryCutoff);
        var localTime = TimeOnly.FromTimeSpan(indiaNow.TimeOfDay);
        cycleInputs["entryWindowStart"] = entryWindowStart;
        cycleInputs["entryCutoff"] = entryCutoff;
        if (!IndexEntryWindowPolicy.AllowsEntry(localTime, entryWindowStart, entryCutoff))
        {
            state.Record(localTime < entryWindowStart ? "WarmingUp" : "EntryCutoff", false,
                localTime < entryWindowStart ? "Waiting for the paper entry window." :
                "New-entry cutoff reached; monitoring only.", tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        // Skip only redundant history loads, never reconciliation, price
        // monitoring, entry controls, or a first read of a newly closed minute.
        var pendingEnd = lastEvaluatedCandleUtc?.AddMinutes(1);
        if (pendingEnd is { } due && handoff.Retry == null &&
            pendingInputs.Ready(due, timeProvider.GetUtcNow(),
                peerRanges?.Open == sessionStart && peerRanges.Nifty == instrument.Id, momentumHistory != null))
        {
            lastEvaluatedCandleUtc = null;
            cycleInputs["inputRecovery"] = true;
        }
        if (MarketEvaluationCadence.AwaitNextClose(lastEvaluatedCandleUtc,
            marketOptions.Value.CandleIntervalSeconds, timeProvider.GetUtcNow()))
        {
            if (nextForecast is { } seed &&
                seed.End == lastEvaluatedCandleUtc?.AddMinutes(1) &&
                peerRanges != null && peerRanges.Nifty == instrument.Id && peerRanges.Open == sessionStart &&
                momentumHistory != null)
                _ = WarmNextForecast(new(seed.Source, seed.End, seed.Bars, seed.Futures, peerRanges,
                    momentumHistory.PriorDays, seed.Forecasts), selectedSource, cancellationToken);
            cycleInputs["lastSpotCandleAtUtc"] = lastEvaluatedCandleUtc;
            state.Record("Scanning", true, pendingEnd is { } at && pendingInputs.Pending(at)
                ? "Waiting for missing Nifty entry inputs in the current minute."
                : "Latest completed candle evaluated; waiting for the next candle.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        var sessionDate = DateOnly.FromDateTime(indiaNow.Date);
        cycleTiming.Enter("FuturesConfirmation");
        var confirmationFuture = await db.Instruments.AsNoTracking().Where(value =>
                value.Exchange == "NSE" && value.Type == InstrumentType.Future &&
                value.TradingSymbol.StartsWith("NIFTY") && value.IsActive &&
                value.ExpiryDate >= sessionDate)
            .OrderBy(value => value.ExpiryDate).ThenBy(value => value.TradingSymbol)
            .FirstOrDefaultAsync(cancellationToken);
        if (confirmationFuture is null)
        {
            state.Record("ConfirmationUnavailable", false,
                "The Nifty futures confirmation instrument is not synchronised.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        cycleInputs["futureSymbol"] = confirmationFuture.TradingSymbol;
        cycleInputs["futureInstrumentId"] = confirmationFuture.Id;
        // One DB snapshot and the same provider as the accepted spot observation.
        // A future imported while the spot query was in flight must not be paired
        // with an older spot snapshot (or a different provider after failover).
        var source = selectedSource;
        var latestClosedOpen=now.AddSeconds(-marketOptions.Value.CandleIntervalSeconds);
        var rows = await db.Candles.AsNoTracking().Where(value =>
                (value.InstrumentId == instrument.Id || value.InstrumentId == confirmationFuture.Id) &&
                value.Source == source &&
                value.IntervalSeconds == marketOptions.Value.CandleIntervalSeconds &&
                value.OpenTimeUtc >= sessionStart && value.OpenTimeUtc < sessionEnd && value.OpenTimeUtc<=latestClosedOpen)
            .OrderBy(value => value.OpenTimeUtc).ToListAsync(cancellationToken);
        var candles = rows.Where(c => c.InstrumentId == instrument.Id).ToList();
        var confirmationCandles = rows.Where(c => c.InstrumentId == confirmationFuture.Id).ToList();
        long? streamVersion = null;
        if (marketOptions.Value.CandleIntervalSeconds == 60 &&
            NiftyClosedMinuteRefresh.CloseAt(now) == NiftyClosedMinuteRefresh.CloseAt(timeProvider.GetUtcNow()))
            streamVersion = entryFeed?.Complete(instrument.Id, confirmationFuture.Id, candles, confirmationCandles);
        if (streamVersion.HasValue)
        {
            cycleInputs["streamMinute"] = true;
            cycleInputs["delivery"] = entryFeed!.Trace();
        }
        cycleInputs["spotCandleCount"] = candles.Count;
        cycleInputs["minimumSpotCandles"] = options.Value.MinimumSignalCandles;
        if (candles.Count < options.Value.MinimumSignalCandles)
        {
            state.Record("WarmingUp", false,
                $"Waiting for minimum pattern data: {candles.Count}/{options.Value.MinimumSignalCandles} completed candles.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        cycleInputs["futureCandleCount"] = confirmationCandles.Count;
        cycleInputs["minimumFutureCandles"] = options.Value.MinimumFuturesConfirmationCandles;
        if (confirmationCandles.Count < options.Value.MinimumFuturesConfirmationCandles)
        {
            state.Record("WarmingUp", false,
                $"Waiting for minimum Nifty futures data: {confirmationCandles.Count}/{options.Value.MinimumFuturesConfirmationCandles} completed candles.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        var latestCandle = candles[^1];
        if (!handoff.Accepts(latestCandle.OpenTimeUtc.AddSeconds(latestCandle.IntervalSeconds))) return;
        cycleInputs["lastSpotCandleAtUtc"] = latestCandle.OpenTimeUtc;
        bool CurrentClose()
        {
            if (latestCandle.IntervalSeconds != 60 ||
                latestCandle.OpenTimeUtc.AddMinutes(1) == NiftyClosedMinuteRefresh.CloseAt(timeProvider.GetUtcNow()))
                return true;
            state.Record("Scanning", true, "Awaiting the current Nifty close; prior minute not evaluated.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return false;
        }
        if (!CurrentClose()) return;
        // A close-aligned cash observation can win the race with native futures.
        // One second is a latency objective, never permission to consume the
        // cursor with the prior minute's volume. The matching commit wakes us.
        if (latestCandle.IntervalSeconds == 60 &&
            (confirmationCandles.Count == 0 ||
             confirmationCandles[^1].OpenTimeUtc != latestCandle.OpenTimeUtc ||
             confirmationCandles[^1].Volume <= 0))
        {
            state.Record("Scanning", true, "Awaiting the matching Nifty futures close with volume.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        if (lastEvaluatedCandleUtc == latestCandle.OpenTimeUtc)
        {
            state.Record("Scanning", true, "Latest completed candle evaluated; waiting for the next candle.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        var candleDecisionTime = latestCandle.OpenTimeUtc.AddSeconds(latestCandle.IntervalSeconds);
        var closeToEvaluationMs = (long)(timeProvider.GetUtcNow() - candleDecisionTime).TotalMilliseconds;
        cycleInputs["closeToEvaluationMs"] = closeToEvaluationMs;
        if (closeToEvaluationMs >= 1000 && scope.ServiceProvider.GetService<NativeMinuteTimings>()
            ?.Read("nifty", source, candleDecisionTime) is { } history)
            cycleInputs["nativeMinuteHistory"] = history;
        var sessionBars = candles.Select(c => new StrategyPriceBar(c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close)).ToArray();
        var nextFill = candleDecisionTime.AddMinutes(1);
        nextForecast = latestCandle.IntervalSeconds == 60 &&
            sessionBars.Length is >= 15 and <= 343 &&
            IndexEntryWindowPolicy.AllowsEntry(TimeOnly.FromTimeSpan(nextFill.ToOffset(TimeSpan.FromMinutes(330)).TimeOfDay),
                entryWindowStart, entryCutoff) &&
            NiftyForecastPolicy.CanEnter(tradeState.TradesToday, tradeState.Additions, tradeState.Forecasts,
                false, tradeState.LastAdditionalExit, nextFill)
            ? new(source, candleDecisionTime, sessionBars, confirmationCandles.Where(c => c.OpenTimeUtc <= latestCandle.OpenTimeUtc).ToArray(),
                tradeState.Forecasts) : null;
        // A restart can recover only a provably unfinished quote read. Never
        // infer non-submission from a missing fill or broker response.
        if (NiftyRecheck.AlreadyDecided(recoverySignals, candleDecisionTime, handoff.Retry))
        {
            var saved = recoverySignals.Where(s => s.MarketDataTimestampUtc == candleDecisionTime).ToArray();
            if (handoff.Retry == null)
            {
                foreach (var row in saved)
                    if (await broker.GetOrderAsync($"{row.Id:N}-ENTRY", cancellationToken) == null &&
                        await NiftyQuoteRecovery.TakeAsync(db, row, timeProvider.GetUtcNow(), cancellationToken)
                            is { } interrupted && handoff.Request(candleDecisionTime, interrupted))
                        return;
            }
            lastEvaluatedCandleUtc = latestCandle.OpenTimeUtc;
            state.Record("Scanning", true,
                "This completed candle already has a durable signal decision; duplicate evaluation was suppressed.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        if (lastEvaluatedCandleUtc == null && handoff.Retry == null && latestCandle.IntervalSeconds == 60 &&
            await CompletedEntryMinute.NoSignal(db.MarketStrategyAudits, "nifty", instrument.Id,
                latestCandle.OpenTimeUtc).AnyAsync(cancellationToken))
        {
            lastEvaluatedCandleUtc = latestCandle.OpenTimeUtc;
            state.Record("Scanning", true, "Resumed completed Nifty no-signal minute after restart.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        var momentumCheckpoint = tradeState.TradesToday < 4 &&
            (tradeState.LatestExit is null || tradeState.LatestExit < candleDecisionTime) &&
            latestCandle.IntervalSeconds == 60 &&
            NiftyMomentumPolicy.Checkpoint(sessionStart, candleDecisionTime, sessionBars.Length);
        var canPrepareMomentum = momentumCheckpoint && momentumHistory != null && peerRanges != null &&
            peerRanges.Nifty == instrument.Id && peerRanges.Open == sessionStart;
        using var momentumLimit = canPrepareMomentum
            ? new NiftyOptionWindow.Deadline(timeProvider, candleDecisionTime, cancellationToken) : null;
        var momentumWindow = new NiftyOptionWindow(source, candleDecisionTime, 6, timeProvider);
        var momentumPreload = momentumLimit == null ? null : LoadMomentumAsync(candleDecisionTime, sessionBars,
            peerRanges!, momentumHistory!.Blocks[sessionBars.Length / 5 - 1], source,
            tradeState.Onsets, tradeState.Pullbacks, momentumWindow,
            momentumLimit.Token);
        cycleTiming.Enter("PreviousSessionAndAlignedFeatures");
        var previousCandidates = await db.Candles.AsNoTracking().Where(value =>
                value.InstrumentId == instrument.Id && value.Source == source &&
                value.IntervalSeconds == marketOptions.Value.CandleIntervalSeconds &&
                value.OpenTimeUtc < sessionStart)
            .OrderByDescending(value => value.OpenTimeUtc).Take(2500)
            .OrderBy(value => value.OpenTimeUtc).ToListAsync(cancellationToken);
        var previousSessionCandles = previousCandidates
            .GroupBy(value => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(value.OpenTimeUtc,
                IndiaTimeZone).Date))
            .OrderByDescending(group => group.Key).Take(5)
            .OrderBy(group => group.Key).SelectMany(group => group.OrderBy(value => value.OpenTimeUtc))
            .ToArray();
        var previousClose = previousSessionCandles.LastOrDefault()?.Close;
        cycleInputs["previousClose"] = previousClose;
        if (previousClose is null)
        {
            state.Record("WarmingUp", false,
                "Previous-session close is unavailable; one persisted session is required.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        var alignedConfirmation = confirmationCandles
            .Where(value => value.OpenTimeUtc <= latestCandle.OpenTimeUtc).ToArray();
        cycleInputs["alignedFutureCandles"] = alignedConfirmation.Length;
        cycleInputs["alignedFutureVolume"] = alignedConfirmation.Sum(value => value.Volume);
        if (alignedConfirmation.Length < 2)
        {
            state.Record("WarmingUp", false,
                "Nifty futures candles are not yet aligned with the Nifty signal candle.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        var features = NiftySignalFeaturePolicy.Calculate(
            candles.Select(value => new StrategyPriceBar(value.OpenTimeUtc,
                value.Open, value.High, value.Low, value.Close)).ToArray(),
            alignedConfirmation.Select(value => new StrategyPriceBar(
                value.OpenTimeUtc, value.Open, value.High, value.Low,
                value.Close, value.Volume)).ToArray(), openingRangeEnd);
        if (features is null)
        {
            state.Record("DataIncomplete", false,
                "Aligned spot/futures volume or opening-range data is unavailable; the strategy fails closed.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        // Incomplete inputs are not decisions. Let the next serial wake retry
        // this close; durable signals above still suppress duplicates.
        if (!CurrentClose()) return;
        var previousClaim = lastEvaluatedCandleUtc;
        lastEvaluatedCandleUtc = latestCandle.OpenTimeUtc;
        if (handoff.Retry == null)
            handoff.Claim(() =>
            {
                if (lastEvaluatedCandleUtc == latestCandle.OpenTimeUtc &&
                    candleRecovery.TryRelease(candleDecisionTime, timeProvider.GetUtcNow()))
                    lastEvaluatedCandleUtc = previousClaim;
            });
        var relativeVolume = features.RelativeFuturesVolume;
        cycleTiming.Enter("StrategyEvaluation");
        long DecisionOffset() => (long)(timeProvider.GetUtcNow() - candleDecisionTime).TotalMilliseconds;
        cycleInputs["closeToStrategyMs"] = DecisionOffset();
        cycleInputs["relativeFuturesVolume"] = relativeVolume;
        var vwap = features.Vwap;
        var fast = features.FastEma;
        var slow = features.SlowEma;
        var atr = features.AtrPercent;
        var openingRangeHigh = features.OpeningRangeHigh;
        var openingRangeLow = features.OpeningRangeLow;
        var sessionId = DeterministicSessionId(DateOnly.FromDateTime(indiaNow.Date));
        var tradesByStrategy = await db.StrategyEvaluations.AsNoTracking()
            .Where(value => value.CandleTimeUtc >= sessionStart && value.CandleTimeUtc < sessionEnd &&
                            value.Outcome == "PaperPositionOpened")
            .GroupBy(value => value.StrategyCode)
            .ToDictionaryAsync(group => group.Key, group => group.Count(), cancellationToken);
        var regimeService = scope.ServiceProvider.GetRequiredService<MarketRegimeService>();
        var regime = await regimeService.EvaluateAsync(new MarketRegimeInput(
            sessionId, latestCandle.OpenTimeUtc, latestCandle.Close, previousClose.Value,
            candles[0].Open, openingRangeHigh, openingRangeLow,
            vwap, fast, slow, atr, relativeVolume, 1m, true), cancellationToken);
        var strategy = scope.ServiceProvider.GetRequiredService<ITradingStrategy>();
        // Rejected/unfilled signals must not consume the strategy's entry cooldown.
        var completedSignals = await (from result in db.PaperTradeResults.AsNoTracking()
            join priorSignal in db.Signals.AsNoTracking() on result.SignalId equals priorSignal.Id
            where priorSignal.InstrumentId == instrument.Id &&
                  priorSignal.MarketDataTimestampUtc >= sessionStart &&
                  priorSignal.MarketDataTimestampUtc < sessionEnd
            orderby priorSignal.MarketDataTimestampUtc descending
            select new { priorSignal.Fingerprint, priorSignal.MarketDataTimestampUtc }).ToArrayAsync(cancellationToken);
        var lastCompletedSignalTime = completedSignals.FirstOrDefault()?.MarketDataTimestampUtc;
        cycleInputs["closeToStrategyInputsMs"] = DecisionOffset();
        var strategyContext = new StrategyEvaluationContext(instrument.Id,
            candleDecisionTime, latestCandle.Close,
            openingRangeHigh, openingRangeLow, relativeVolume,
            regime.Regime, regime.DirectionalBias, regime.Confidence, regime.TradingPermitted, true,
            lastCompletedSignalTime,
            tradeState.TradesToday)
        {
            RelaxedNiftyEntries = true,
            LastEntryByStrategy = completedSignals
                .GroupBy(x => StrategyEvaluationContext.SetupId(x.Fingerprint.Split(':')[0]))
                .ToDictionary(g => g.Key, g => g.Max(x => x.MarketDataTimestampUtc)),
            CandleIntervalSeconds = marketOptions.Value.CandleIntervalSeconds,
            Vwap = vwap,
            FastEma = fast,
            SlowEma = slow,
            AtrPercent = atr,
            RecentCandles = candles.TakeLast(30).Select(value => new StrategyPriceBar(
                value.OpenTimeUtc, value.Open, value.High, value.Low, value.Close)).ToArray(),
            TradesByStrategyToday = tradesByStrategy
        };
        strategyContext = strategyContext with
        {
            MarketStructure = MarketStructureAnalyzer.Analyze(strategyContext.RecentCandles)
        };
        var shadowStructure = NiftySignalFeaturePolicy.EntryStructure(strategyContext);
        var previousBars=previousSessionCandles.Select(c=>new StrategyPriceBar(c.OpenTimeUtc,c.Open,c.High,c.Low,c.Close)).ToArray();
        var priceOptions = scope.ServiceProvider.GetRequiredService<IOptions<PriceActionStrategyOptions>>().Value;
        var charts = IndexChartStrategies.Discover(strategy, strategyContext, sessionBars, priceOptions,
            out var discovered, out var scannedCharts);
        var chartContext = IndexChartStrategies.ChartContext(strategyContext);
        cycleInputs["chartScans"] = scannedCharts;
        cycleInputs["closeToChartsMs"] = DecisionOffset();
        cycleInputs["chartRegime"] = strategyContext.Regime.ToString();
        if (latestCandle.IntervalSeconds == 60 && sessionBars.Length >= 16 && scannedCharts.Length == 0)
            await evidenceRecorder.RecordAsync("nifty", "regular", "ChartScan",
                !chartContext.RegimeTradingPermitted ? "ChartRegimeBlocked" : "ChartInputsIncomplete",
                $"Nifty {candleDecisionTime:O}: {string.Join(" ", discovered.FailedConditions)}",
                timeProvider.GetUtcNow(), new { candleDecisionTime, regime = strategyContext.Regime.ToString() }, cancellationToken);
        var strategyEvaluation = discovered;
        var entryRejections = new List<string>();
        StrategySignal? Qualify(StrategyEvaluationContext context, StrategySignal candidate)
        {
            var result = NiftyEntryOpportunityPolicy.EvaluateIndependent(context, candidate,
                sessionBars, previousBars, timeProvider.GetUtcNow());
            entryRejections.AddRange(result.FailedConditions);
            return result.Signal;
        }
        var choices = new List<(StrategySignal Signal, Guid? Contract)>();
        void AddSignal(StrategySignal? value, Guid? contract = null)
        {
            if (value == null || choices.Any(x => StrategyEvaluationContext.SetupId(x.Signal.StrategyId) ==
                StrategyEvaluationContext.SetupId(value.StrategyId) &&
                x.Signal.Direction == value.Direction && x.Contract == contract)) return;
            choices.Add((value, contract));
        }
        if (latestCandle.IntervalSeconds == 60)
        {
            foreach (var candidate in charts)
                AddSignal(Qualify(chartContext, candidate));
            // Preserve the spent-opening evidence for the OI barrier when no chart qualified.
            discovered = discovered with { Signal = choices.FirstOrDefault().Signal };
            var early = EarlyContinuationEntryPolicy.EvaluateNifty(strategyContext.RecentCandles, strategyContext.Vwap);
            if (early.Direction != null && EarlyContinuationEntryPolicy.ToSignal(strategyContext, early) is { } continuation)
                AddSignal(Qualify(strategyContext, continuation));
        }
        else
        {
            discovered = strategy.EvaluateDetailed(strategyContext);
            var alternatives = discovered.Signal is { } selected ? strategy.ConfirmedAlternatives(strategyContext, selected) : [];
            strategyEvaluation = NiftyEntryOpportunityPolicy.Evaluate(strategyContext, discovered,
                sessionBars, previousBars, now, alternatives);
            AddSignal(strategyEvaluation.Signal);
        }
        using var entryPremium = new NiftyEntryPremium(source, candleDecisionTime, timeProvider, cancellationToken);
        var peerSource = paperDataSource?.GetSource("SENSEX");
        var momentumWait = timeProvider.GetTimestamp();
        var pending = NiftyPendingInputs.Missing.None;
        if (momentumCheckpoint && strategyContext.RegimeTradingPermitted)
        {
            if (momentumPreload is null || momentumLimit is null || momentumHistory is null || peerRanges is null)
            {
                cycleInputs["niftyMomentum"] = "Waiting for synchronized reference sessions";
                if (peerRanges is null) pending |= NiftyPendingInputs.Missing.Peer;
                if (momentumHistory is null) pending |= NiftyPendingInputs.Missing.History;
            }
            else if (await ReadMomentumAsync(momentumPreload, strategyContext, sessionBars, peerRanges,
                momentumHistory.Blocks[sessionBars.Length / 5 - 1], source, tradeState.Onsets, tradeState.Pullbacks, momentumWindow,
                entryPremium, momentumLimit.Token, cancellationToken) is { } candidate)
            {
                var offer = NiftyEntryOpportunityPolicy.OfferMomentum(strategyContext, candidate.Signal,
                    sessionBars, previousBars, timeProvider.GetUtcNow());
                if (offer.Signal is not null)
                {
                    AddSignal(offer.Signal, candidate.Contract);
                }
                else
                {
                    cycleInputs["momentumRejected"] = offer.FailedConditions;
                    entryRejections.Add($"{candidate.Signal.StrategyId} {(candidate.Signal.Direction == Direction.Buy ? "CE" : "PE")}: {string.Join(" ",offer.FailedConditions)}");
                }
            }
        }
        var historyRemaining = TimeSpan.FromMilliseconds(700) - timeProvider.GetElapsedTime(momentumWait);
        if(tradeState.TradesToday<3 &&
            strategyContext.CandleIntervalSeconds==60 && strategyContext.RegimeTradingPermitted && candleDecisionTime<=now)
        {
            if(peerRanges is null)
            {
                cycleInputs["peerTurn"]="Waiting for 20 complete shared reference sessions";
                pending |= NiftyPendingInputs.Missing.Peer;
            }
            else if(peerRanges.Nifty==instrument.Id &&
                NiftyPeerTurnEntryPolicy.Latest(sessionBars,sessionStart,candleDecisionTime,peerRanges.NiftyRange) is {} turn)
            {
                var peer=await ReadPeerTurnAsync(db,strategyContext,turn,peerRanges,cancellationToken);
                if (peer is not null && Qualify(strategyContext, peer) is { } peerEntry)
                {
                    var activity = peerVolumes?.Read("nifty", peerEntry.StrategyId, sessionBars, peerEntry.Direction);
                    cycleInputs["peerTurnAbsorption"] = activity?.Reason ?? "Incomplete leader volumes";
                    if (activity is { Rejected:true } blocked)
                        entryRejections.Add($"{peerEntry.StrategyId} {(peerEntry.Direction == Direction.Buy ? "CE" : "PE")}: {blocked.Reason}");
                    else AddSignal(peerEntry);
                }
            }
        }
        var failedRebound = NiftyEntryOpportunityPolicy.OfferFailedRebound(new(null,[]),
            strategyContext, sessionBars, previousBars, timeProvider.GetUtcNow());
        if (failedRebound.FailedConditions.Count != 0)
            entryRejections.Add($"{NiftyFailedReboundPolicy.Id} PE: {string.Join(" ",failedRebound.FailedConditions)}");
        AddSignal(failedRebound.Signal);
        cycleInputs["closeToForecastMs"] = DecisionOffset();
        var forecastEligible =
            strategyContext is { CandleIntervalSeconds: 60, DataTradingPermitted: true, RegimeTradingPermitted: true } &&
            NiftyForecastPolicy.CanEnter(tradeState.TradesToday, tradeState.Additions, tradeState.Forecasts,
                false, tradeState.LastAdditionalExit, candleDecisionTime);
        if (forecastEligible && peerRanges is null) pending |= NiftyPendingInputs.Missing.Peer;
        if (forecastEligible && momentumHistory is null) pending |= NiftyPendingInputs.Missing.History;
        if (forecastEligible &&
            peerRanges is not null && peerRanges.Nifty == instrument.Id && peerRanges.Open == sessionStart &&
            momentumHistory is not null &&
            await ReadForecastAsync(db, PaperMarketDataGateway.Resolve(scope.ServiceProvider),
                strategyContext, sessionBars, alignedConfirmation, peerRanges, momentumHistory.PriorDays,
                source, tradeState.Forecasts, timeProvider.GetUtcNow() + historyRemaining, cancellationToken) is { } extra)
        {
            AddSignal(extra.Signal, extra.Contract);
        }
        var portfolio = choices.Where(item => handoff.Retry?.Signal is not { } retry ||
                StrategyEvaluationContext.SetupId(retry.StrategyId) == StrategyEvaluationContext.SetupId(item.Signal.StrategyId)
                && retry.Direction == item.Signal.Direction)
            .OrderByDescending(x => x.Signal.Confidence).ThenBy(x => x.Signal.StrategyId,StringComparer.Ordinal).ToArray();
        cycleInputs["portfolio"] = portfolio.Select(x => new { x.Signal.StrategyId, x.Signal.Direction }).ToArray();
        if (portfolio.Length != 0)
            strategyEvaluation = strategyEvaluation with { Signal = portfolio[0].Signal };
        if (portfolio.Length != 0 || entryRejections.Count != 0)
            cycleInputs["entryRejections"] = entryRejections;
        if (entryRejections.Count != 0)
        {
            strategyEvaluation = strategyEvaluation with
            {
                FailedConditions = [..entryRejections, ..strategyEvaluation.FailedConditions]
            };
        }
        var momentumContract = portfolio.FirstOrDefault().Contract;
        var signal = strategyEvaluation.Signal;
        bool RouteChanged() => DataSource != source ||
            (momentumContract.HasValue || signal?.StrategyId == NiftyPeerTurnEntryPolicy.Id ||
                cycleInputs.ContainsKey("niftyForecast")) && paperDataSource?.GetSource("SENSEX") != peerSource;
        if (RouteChanged())
        {
            if (handoff.Request(candleDecisionTime, new())) lastEvaluatedCandleUtc = null;
            state.Record("Scanning", true, "The index feed changed during Nifty selection; fresh inputs required.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }
        if (latestCandle.IntervalSeconds == 60 && handoff.Retry?.Signal == null)
            scope.ServiceProvider.GetService<StrategyRadar>()?.Record("nifty", candleDecisionTime,
                scannedCharts, charts, portfolio.Select(x =>
                    (x.Signal.StrategyId, x.Signal.Direction, x.Signal.ExpiresAtUtc)));
        if (signal is null && handoff.Retry == null &&
            latestCandle.IntervalSeconds == 60)
        {
            if (cycleInputs.GetValueOrDefault("niftyMomentum") is "Incomplete synchronized peer candles" ||
                cycleInputs.GetValueOrDefault("niftyForecast") is "Incomplete synchronized reference")
                pending |= NiftyPendingInputs.Missing.Candles;
            if (pendingInputs.Defer(candleDecisionTime, timeProvider.GetUtcNow(), pending))
            {
                cycleInputs["pendingInputs"] = pending.ToString();
                state.Record("Scanning", true, "Waiting for missing Nifty entry inputs in the current minute.",
                    tradeState.TradesToday, tradeState.RealisedPnl);
                return;
            }
        }
        var signalAt = timeProvider.GetUtcNow();
        cycleInputs["closeToSignalMs"] = (long)(signalAt - candleDecisionTime).TotalMilliseconds;
        var preEntryStateV2 = MarketStateRouterV2.Analyze(strategyContext.RecentCandles,
            vwap, fast, slow);
        // Observation-only challenger. It records a persistent multi-candle thesis but
        // cannot create or modify a StrategySignal, paper position, risk decision or order.
        scope.ServiceProvider.GetService<DirectionalObservationWriter>()?.Enqueue("nifty", instrument.Id,
            candleDecisionTime, strategyContext.RecentCandles, vwap,
            openingRangeHigh, openingRangeLow);
        var marketStateV2 = preEntryStateV2;
        var multiTimeframeV2 = MultiTimeframeDecisionPolicy.Analyze(
            candles.Select(value => new StrategyPriceBar(value.OpenTimeUtc, value.Open,
                value.High, value.Low, value.Close)).ToArray(), signal?.Direction,
            openingRangeHigh, openingRangeLow);
        if (!await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                value.Market == "nifty" && value.Outcome == "DecisionSnapshot:v2" &&
                value.UnderlyingInstrumentId == instrument.Id &&
                value.CandleTimeUtc == candleDecisionTime, cancellationToken))
        {
            var snapshot = new DecisionFeatureSnapshotV2("decision-dataset-v2", "nifty",
                candleDecisionTime, latestCandle.Close,
                signal?.StrategyId ?? strategy.StrategyId, signal?.Direction,
                signal?.Confidence ?? 0m, marketStateV2,
                signal is null ? "Scanning" : "Candidate",
                vwap, fast, slow, atr, relativeVolume, openingRangeHigh, openingRangeLow,
                signal?.ProposedStopLoss, signal?.ProposedTarget,
                [.. (signal?.SupportingReasons ?? []), .. multiTimeframeV2.Evidence],
                strategyEvaluation.FailedConditions);
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", instrument.Id,
                candleDecisionTime, "DecisionSnapshot:v2", signal?.Confidence ?? 0m,
                JsonSerializer.Serialize(snapshot)));
            await db.SaveChangesAsync(cancellationToken);
        }
        if (signal is null)
        {
            var noSignalReasons = strategyEvaluation.FailedConditions;
            await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                relativeVolume, regime, "NoSignal", noSignalReasons,
                null, null, null, cancellationToken, shadowStructure);
            state.Record("Scanning", true,
                $"Scanning each completed candle across the price-action portfolio. " +
                $"{string.Join(" ", noSignalReasons)} " +
                "The no-trade reason is stored for this completed candle.",
                tradeState.TradesToday, tradeState.RealisedPnl);
            return;
        }

        // All candidates were discovered on this close. Serialize admissions so
        // subsequent candidates see each fill and its capital consumption.
        var commonInputs = cycleInputs;
        foreach (var item in portfolio)
        {
            cancellationToken.ThrowIfCancellationRequested();
            signal = item.Signal;
            momentumContract = item.Contract;
            cycleInputs = new(commonInputs);
            var stopped = RouteChanged() ? "FeedChanged" : handoff.Pending ? "FeedRecheckPending" :
                timeProvider.GetUtcNow() >= candleDecisionTime.AddSeconds(latestCandle.IntervalSeconds)
                    ? "DecisionWindowClosed" : tradeState.Additions > 0 && tradeState.TradesToday >= 9
                    ? "DailyTradeLimitAfterAddition" : null;
            if (stopped != null)
            {
                entryRejections.Add($"Remaining entries from {signal.StrategyId}: {stopped}");
                break;
            }
            if (timeProvider.GetUtcNow() >= signal.ExpiresAtUtc)
            {
                entryRejections.Add($"{signal.StrategyId} {(signal.Direction == Direction.Buy ? "CE" : "PE")}: SignalExpired at {signal.ExpiresAtUtc:O}");
                continue;
            }
            multiTimeframeV2 = MultiTimeframeDecisionPolicy.Analyze(sessionBars, signal.Direction,
                openingRangeHigh, openingRangeLow);
            await ProcessEntryAsync(signal);
        }

        async Task ProcessEntryAsync(StrategySignal signal)
        {
            var firstEntryTiming = FirstEntryTimingPolicy.Evaluate(strategyContext.RecentCandles,
                signal.Direction);
            var retestPricePermitted = NiftyBreakoutRetestStrategy.AllowsCurrentPrice(signal, currentPrice);
            if (!firstEntryTiming.Permitted || !retestPricePermitted)
            {
                var timingReasons = !firstEntryTiming.Permitted ? firstEntryTiming.Reasons :
                    ["Current Nifty price no longer holds the retest pivot or is beyond its chase boundary."];
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "EntryTimingRejected", timingReasons,
                    signal, null, null, cancellationToken, shadowStructure);
                state.Record("EntryTimingRejected", true, string.Join(" ", timingReasons),
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString());
                return;
            }

            // Preserve the Nifty strategy itself, but prevent the same completed move from
            // immediately reopening after an exit. A clock-only cooldown cannot prove that
            // a new setup exists, so require a completed pullback/rejection reset instead.
            var priorSameDirectionExit = await (from result in db.PaperTradeResults.AsNoTracking()
                join priorSignal in db.Signals.AsNoTracking() on result.SignalId equals priorSignal.Id
                where priorSignal.InstrumentId == instrument.Id &&
                      priorSignal.Direction == signal.Direction &&
                      result.ClosedAtUtc >= sessionStart && result.ClosedAtUtc < sessionEnd
                orderby result.ClosedAtUtc descending
                select (DateTimeOffset?)result.ClosedAtUtc).FirstOrDefaultAsync(cancellationToken);
            var persistentDirectionalContext = ProfessionalTradeFramework.Map(marketStateV2) ==
                                               ProfessionalTradeRegime.Directional;
            var reentryDecision = NiftyFailedReboundPolicy.CheckReentry(signal, strategyContext.RecentCandles
                    .Where(bar => bar.OpenTimeUtc.AddSeconds(marketOptions.Value.CandleIntervalSeconds) <= now).ToArray(),
                priorSameDirectionExit, persistentDirectionalContext);
            // A persistent thesis is not fresh post-exit evidence. Continuation bases remain eligible.
            if (!reentryDecision.Permitted)
            {
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "StructuralReentryRejected", reentryDecision.Reasons,
                    signal, null, null, cancellationToken, shadowStructure);
                state.Record("StructuralReentryRejected", true,
                    string.Join(" ", reentryDecision.Reasons), tradeState.TradesToday,
                    tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString());
                return;
            }

            shadowStructure = NiftySignalFeaturePolicy.EntryStructure(strategyContext, signal);

            var fullSessionBars = candles
                .Where(value => value.OpenTimeUtc.AddSeconds(value.IntervalSeconds) <= now)
                .Select(value => new StrategyPriceBar(value.OpenTimeUtc,
                    value.Open, value.High, value.Low, value.Close)).ToArray();
            var preQuoteGate = NiftyPreQuoteEntryGatePolicy.Evaluate(
                TimeOnly.FromDateTime(indiaNow.DateTime), fullSessionBars,
                previousSessionCandles.Select(value => new StrategyPriceBar(value.OpenTimeUtc,
                    value.Open, value.High, value.Low, value.Close)).ToArray(),
                signal.Direction, shadowStructure, multiTimeframeV2,
                marketOptions.Value.CandleIntervalSeconds,
                strategyContext.CurrentPrice * strategyContext.AtrPercent / 100m,
                strategyContext.OpeningRangeHigh, strategyContext.OpeningRangeLow, relaxedNiftyEntries: true,
                applyNiftyMorningQuality: true, strategy: signal.StrategyId,completedRetest:signal.Opportunity?.RetestPattern);
            if (!preQuoteGate.Permitted)
            {
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, preQuoteGate.RejectionOutcome,
                    preQuoteGate.Reasons,
                    signal, null, null, cancellationToken, shadowStructure);
                state.Record(preQuoteGate.RejectionOutcome, true,
                    preQuoteGate.RejectionOutcome == "MarketLocationRejected"
                        ? $"{preQuoteGate.LocationContext}. {string.Join(" ", preQuoteGate.Reasons)}"
                        : string.Join(" ", preQuoteGate.Reasons),
                    tradeState.TradesToday, tradeState.RealisedPnl,
                    signalId: signal.SignalId, direction: signal.Direction.ToString());
                return;
            }

            if (signal.Opportunity is { } originalIntent && timeProvider.GetUtcNow() > originalIntent.ExpiresAtUtc)
            {
                const string reason = "Signal deadline passed before option-interest and quote acquisition.";
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "EntryDeadlineExpired", [reason], signal, null, null,
                    cancellationToken, shadowStructure);
                state.Record("EntryDeadlineExpired", false, reason, tradeState.TradesToday, tradeState.RealisedPnl,
                    signalId: signal.SignalId, direction: signal.Direction.ToString());
                return;
            }
            var underlyingRiskDistance = NiftyEntryOpportunityPolicy.InterestBarrierDistance(strategyContext, discovered, signal);
            if (signal.StrategyId == NiftyForecastPolicy.Interest)
                cycleInputs["niftyInterestBarrierDistance"] = underlyingRiskDistance;
            // While flat the final direction and strike inputs are known now.
            // Start the same single read before OI and admission; no entry is
            // submitted here. Hedge and recovery paths retain their original order.
            var growwGateway = PaperMarketDataGateway.Resolve(scope.ServiceProvider);
            Task<EntryOption?> PrepareAsync(StrategySignal candidate, bool early) =>
                PrepareOptionAsync(db, growwGateway, entryPremium, candidate, momentumContract, currentPrice,
                    DateOnly.FromDateTime(indiaNow.Date), persistentDirectionalContext, sessionBars,
                    latestCandle.IntervalSeconds, candleDecisionTime, early, cancellationToken);
            var preloadContract = tradeState.OpenPositions.Count == 0 && handoff.Retry == null;
            var prepared = preloadContract ? await PrepareAsync(signal, true) : null;
            var optionInterest = await OptionOpenInterestEntryContext.EvaluateAsync(db, instrument.Id,
                signal.Direction, strategyContext.CurrentPrice, underlyingRiskDistance, now,
                cancellationToken, relaxedNiftyEntries: true);
            var optionInterestOutcome = !optionInterest.Available
                ? "OptionOpenInterestUnavailable"
                : optionInterest.Permitted
                    ? "OptionOpenInterestAccepted"
                    : "OptionOpenInterestBarrierRejected";
            await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                relativeVolume, regime, optionInterestOutcome, optionInterest.Reasons,
                signal, null, null, cancellationToken, shadowStructure);
            if (!optionInterest.Permitted)
            {
                state.Record("OptionOpenInterestBarrierRejected", true,
                    string.Join(" ", optionInterest.Reasons), tradeState.TradesToday,
                    tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString());
                return;
            }

            var strongRegimeAligned = regime.DirectionalBias == signal.Direction &&
                regime.Regime is MarketRegime.GapDownContinuation or MarketRegime.GapUpContinuation or
                    MarketRegime.StrongBearishTrend or MarketRegime.StrongBullishTrend;
            var entryQuality = PaperEntryQualityPolicy.Evaluate(shadowStructure, signal.Direction,
                signal.StrategyId, strongRegimeAligned, regime.Confidence, relativeVolume,
                relaxedNiftyEntries: true, completedBars: fullSessionBars);
            if (!entryQuality.Permitted)
            {
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "EntryQualityRejected", entryQuality.Reasons,
                    signal, null, null, cancellationToken, shadowStructure);
                state.Record("EntryQualityRejected", true, string.Join(" ", entryQuality.Reasons),
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString());
                return;
            }

            var entryChain = EntryChainConsistencyPolicy.Evaluate(
                ProfessionalTradeFramework.Map(marketStateV2), entryQuality);
            cycleInputs["entryChain"] = entryChain;
            if (!entryChain.Permitted)
            {
                state.Record("EntryQualityRejected", false, string.Join(" ", entryChain.Reasons),
                    tradeState.TradesToday, tradeState.RealisedPnl);
                return;
            }

            var adaptiveDecision = AdaptivePaperTradePolicy.Evaluate(tradeState.TradesToday,
                int.MaxValue, tradeState.ConsecutiveLosses,
                int.MaxValue, tradeState.LastLossAtUtc, now,
                0, false,
                0);
            if (!adaptiveDecision.Permitted)
            {
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "AdaptiveRiskRejected", adaptiveDecision.Reasons,
                    signal, null, null, cancellationToken, shadowStructure);
                state.Record("AdaptiveRiskRejected", true, string.Join(" ", adaptiveDecision.Reasons),
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString());
                return;
            }

            var hasOpposingExposure = tradeState.OpenPositions.Any(open =>
                open.Signal.Direction != signal.Direction);
            if (hasOpposingExposure)
            {
                if (!options.Value.SelectiveHedgingEnabled)
                {
                    state.Record("HedgeRejected", true,
                        "An opposite setup was detected, but selective paper hedging is disabled.",
                        tradeState.TradesToday, tradeState.RealisedPnl);
                    return;
                }
                var hedgeDecision = SelectiveHedgePolicy.Evaluate(new SelectiveHedgeInput(
                        true,
                        tradeState.OpenPositions.Any(open =>
                            open.Signal.StrategyId.StartsWith("selective-hedge-", StringComparison.Ordinal)),
                        atr, relativeVolume, signal.Confidence, regime.Regime),
                    options.Value.HedgeMinimumAtrPercent,
                    options.Value.HedgeMinimumRelativeFuturesVolume,
                    options.Value.HedgeMinimumSignalConfidence);
                if (!hedgeDecision.Approved)
                {
                    await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                        latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                        relativeVolume, regime, "HedgeRejected", hedgeDecision.Reasons,
                        signal, null, null, cancellationToken, shadowStructure);
                    state.Record("HedgeRejected", true, string.Join(" ", hedgeDecision.Reasons),
                        tradeState.TradesToday, tradeState.RealisedPnl);
                    return;
                }
                signal = signal with
                {
                    StrategyId = $"selective-hedge-{signal.StrategyId}",
                    SupportingReasons = signal.SupportingReasons
                        .Append("Opposite long-option hedge qualified by volatility policy.").ToArray()
                };
            }

            var audit = scope.ServiceProvider.GetRequiredService<IPaperLifecycleAuditStore>();
            if (!preloadContract) prepared = await PrepareAsync(signal, false);
            if (prepared is null)
            {
                if (handoff.Retry?.QuoteClaimed == true) return;
                handoff.Decided();
                await audit.PersistSignalAsync(signal, cancellationToken);
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "OptionUnavailable",
                    ["No valid Nifty option contract was available."], signal, null, null,
                    cancellationToken, shadowStructure);
                state.Record("OptionUniverseUnavailable", false,
                    "A Nifty signal qualified, but no valid Nifty option contract was available. Index execution is blocked.",
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString());
                return;
            }

            var (selectedOption, afternoon, responseWindow, read) = prepared;
            if (handoff.Retry?.Matches(signal, selectedOption.InstrumentId, timeProvider.GetUtcNow()) == false)
            {
                state.Record("EntryRevalidationRejected", false, "Replacement feed did not confirm the same unexpired Nifty entry.",
                    tradeState.TradesToday, tradeState.RealisedPnl);
                return;
            }
            if (handoff.Retry is { QuoteClaimed: true, Signal: { } originalSignal })
                signal = signal with { SignalId = originalSignal.SignalId };
            var duplicateActiveContract = ActiveContractEntryPolicy.IsDuplicate(
                tradeState.OpenPositions.Select(open => new ActiveContractExposure(
                    open.Entry.InstrumentId, open.Entry.Direction)),
                selectedOption.InstrumentId,
                Direction.Buy);
            if (duplicateActiveContract)
            {
                handoff.Decided();
                await audit.PersistSignalAsync(signal, cancellationToken);
                var reason = $"{selectedOption.TradingSymbol} already has an active long paper position; " +
                             "the existing position will continue to be managed instead of adding duplicate exposure.";
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "DuplicateActiveContract", [reason],
                    signal, selectedOption, null, cancellationToken, shadowStructure);
                state.Record("DuplicateActiveContract", true, reason,
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString(), optionSymbol: selectedOption.TradingSymbol,
                    optionType: selectedOption.Type.ToString(), optionExpiry: selectedOption.ExpiryDate,
                    optionStrike: selectedOption.StrikePrice, optionLotSize: selectedOption.LotSize);
                return;
            }

            var premiumTask = read.Value;
            // Sizing is only required for a new entry. A slow configuration read must
            // never sit in front of position recovery, management or candle evaluation.
            cycleTiming.Enter("EntryLotConfiguration");
            if (await ReadEntryLotsAsync(signal, cancellationToken) is not { } configuredLots)
            {
                state.Record("EntrySizingUnavailable", false,
                    "Could not confirm Nifty lots within the entry window; no submission.",
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId);
                return;
            }
            cycleInputs["configuredLots"] = configuredLots;
            cycleTiming.Enter("EntrySignalJournal");
            var quoteAgeLimit = TimeSpan.FromSeconds(marketOptions.Value.MaximumAgeSeconds);
            var contractRequest = new GrowwQuoteRequest("NSE", "FNO", selectedOption.TradingSymbol);
            var quoteStartedAt = timeProvider.GetUtcNow();
            using var quoteCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pendingQuote = EntryQuoteAcquisition.ReadAsync(growwGateway.GetQuoteAsync, protectionQuotes,
                contractRequest, timeProvider, quoteAgeLimit, signal.Opportunity?.ExpiresAtUtc ?? signal.ExpiresAtUtc,
                quoteCancellation.Token, latestCandle.Source);
            // Only the read overlaps the durable claim; no risk, fill or live action
            // before persistence. A journal failure is never a quote retry.
            if (handoff.Retry?.QuoteClaimed != true)
            {
                try
                {
                    handoff.Decided();
                    NiftyQuoteRecovery.Stage(db, signal, selectedOption.InstrumentId);
                    await audit.PersistSignalAsync(signal, cancellationToken);
                }
                catch
                {
                    await quoteCancellation.CancelAsync();
                    try { await pendingQuote; } catch (Exception) { /* preserve the persistence error */ }
                    throw;
                }
            }
            var journaledAt = timeProvider.GetUtcNow();
            cycleTiming.Enter("EntryQuote");
            EntryQuoteAcquisition.Receipt receipt;
            try
            {
                receipt = await pendingQuote;
                cancellationToken.ThrowIfCancellationRequested();
                if (receipt.Quote.Source == latestCandle.Source && protectionQuotes?.TryGetObservation(
                        contractRequest, timeProvider.GetUtcNow(), out var latestBook, requiredSource: latestCandle.Source) == true &&
                    latestBook.ReceivedAtUtc > receipt.ReceivedAtUtc &&
                    latestBook.Quote.LastTradeTimeEpochMilliseconds >= receipt.Quote.LastTradeTimeEpochMilliseconds)
                    receipt = new(latestBook.Quote, latestBook.ReceivedAtUtc, true);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                NiftyQuoteRecovery.Transient(ex))
            {
                if (handoff.Retry == null && timeProvider.GetUtcNow() < signal.ExpiresAtUtc &&
                    (signal.Opportunity == null || timeProvider.GetUtcNow() <= signal.Opportunity.ExpiresAtUtc) &&
                    await NiftyQuoteRecovery.SealAsync(db, signal, true, cancellationToken) &&
                    handoff.Request(candleDecisionTime, new(signal, selectedOption.InstrumentId) { QuoteClaimed = true }))
                {
                    // The claim is the durable interruption audit. Do not consume
                    // the unique strategy-evaluation row with a provisional timeout:
                    // a recovered fill must still count against the strategy limit.
                    lastEvaluatedCandleUtc = null;
                    return;
                }
                const string reason = "No current option quote within the entry deadline and freshness budget.";
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr, relativeVolume,
                    regime, "EntryQuoteTimeout", [reason], signal, selectedOption, null, cancellationToken, shadowStructure);
                state.Record("EntryQuoteTimeout", false, reason, tradeState.TradesToday, tradeState.RealisedPnl,
                    signalId: signal.SignalId, optionSymbol: selectedOption.TradingSymbol);
                return;
            }
            var quotedAt = timeProvider.GetUtcNow();
            cycleTiming.Enter("EntryAdmission");
            if (handoff.Retry?.QuoteClaimed != true &&
                !await NiftyQuoteRecovery.SealAsync(db, signal, false, cancellationToken)) return;
            var quote = receipt.Quote;
            if (RouteChanged() || quote.Source != latestCandle.Source)
            {
                if (RouteChanged() &&
                    handoff.Request(candleDecisionTime, new(signal, selectedOption.InstrumentId)))
                    lastEvaluatedCandleUtc = null;
                state.Record("EntryRevalidationRejected", false, "Nifty quote and decision must use the same provider.",
                    tradeState.TradesToday, tradeState.RealisedPnl);
                return;
            }
            var tradingDate = DateOnly.FromDateTime(indiaNow.Date);
            var hasCorrelatedSensexExposure = await (from openPosition in db.MarketPaperPositions.AsNoTracking()
                join openInstrument in db.Instruments.AsNoTracking()
                    on openPosition.ExecutionInstrumentId equals openInstrument.Id
                where openPosition.Market == "sensex" && openPosition.Status == "Active" &&
                      (signal.Direction == Direction.Buy
                          ? openInstrument.Type == InstrumentType.CallOption
                          : openInstrument.Type == InstrumentType.PutOption)
                select openPosition.Id).AnyAsync(cancellationToken);
            var riskOptions = scope.ServiceProvider.GetRequiredService<IOptions<PreliminaryRiskOptions>>().Value;
            var existingCapitalExposure = tradeState.OpenPositions.Sum(open =>
                open.Entry.AverageFillPrice.GetValueOrDefault() * open.RemainingQuantity);
            var openUnrealisedPnl = state.GetCurrent().ActivePositionMarks?.Sum(mark =>
                mark.UnrealisedPnl.GetValueOrDefault()) ?? 0m;
            var admission = NiftyOptionAdmissionPolicy.Evaluate(new(
                quote, options.Value.PermissivePaperExecution,
                options.Value.MaximumOptionSpreadPercent,
                options.Value.MaximumOptionPremium,
                options.Value.MinimumOptionVolume,
                options.Value.MinimumOptionOpenInterest,
                tradingDate, selectedOption.ExpiryDate,
                options.Value.OptionStopLossPercent,
                options.Value.OptionRewardToRiskRatio, selectedOption.TickSize,
                selectedOption.LotSize, configuredLots,
                new ProfessionalTradeAssessmentInput("nifty",
                    entryChain.PlanRegime, signal.Confidence,
                    relativeVolume, shadowStructure.RoomToRiskRatio,
                    null, null, null, 0, null, null, 0m,
                    hasCorrelatedSensexExposure, tradeState.ConsecutiveLosses,
                    reentryDecision.NewStructureObserved),
                new PaperPortfolioRiskInput(0m, 0m, selectedOption.LotSize,
                    configuredLots, riskOptions.MaximumRiskPerTrade,
                    riskOptions.MaximumCapitalExposure, existingCapitalExposure,
                    tradeState.RealisedPnl, openUnrealisedPnl,
                    options.Value.MaximumDailyLoss, tradeState.OpenPositions.Count,
                    options.Value.MaximumConcurrentPositions, killSwitchActive,
                    true, fresh, dailyLossLimitOverridden)));
            var pricing = admission.Pricing;
            if (!pricing.Approved)
            {
                var rejected = new RiskDecisionResult(false, 0, 0m, 0m,
                    pricing.RejectionReasons, 0m, 0m);
                var rejectedProposal = new PaperOptionExecutionProposal(
                    selectedOption.InstrumentId, selectedOption.TradingSymbol,
                    selectedOption.Type.ToString(), selectedOption.ExpiryDate,
                    selectedOption.StrikePrice, selectedOption.LotSize,
                    configuredLots, quote.OfferPrice ?? quote.LastPrice,
                    0m, 0m);
                await audit.PersistRiskDecisionAsync(signal.SignalId, rejected, cancellationToken,
                    rejectedProposal);
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "OptionQuoteRejected", pricing.RejectionReasons,
                    signal, selectedOption, quote.OfferPrice ?? quote.LastPrice, cancellationToken,
                    shadowStructure);
                state.Record("LiquidityRejected", false,
                    $"{selectedOption.TradingSymbol} was rejected: {string.Join(" ", pricing.RejectionReasons)}",
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString(), optionSymbol: selectedOption.TradingSymbol,
                    optionType: selectedOption.Type.ToString(), optionExpiry: selectedOption.ExpiryDate,
                    optionStrike: selectedOption.StrikePrice, optionLotSize: selectedOption.LotSize);
                return;
            }

            var maximumLots = configuredLots;
            var protective = (StopLoss: admission.StopLoss, Target: admission.Target);
            var professionalPlan = admission.ProfessionalPlan!;
            if (!professionalPlan.Permitted)
            {
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "ProfessionalPlanRejected", professionalPlan.Reasons,
                    signal, selectedOption, pricing.EntryPrice, cancellationToken, shadowStructure);
                state.Record("ProfessionalPlanRejected", true,
                    string.Join(" ", professionalPlan.Reasons), tradeState.TradesToday,
                    tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString(), optionSymbol: selectedOption.TradingSymbol);
                return;
            }
            var premiumWait = timeProvider.GetTimestamp();
            var evidence = await premiumTask;
            if (responseWindow != null || afternoon != null)
                cycleInputs["niftyPremiumRead"] = new
                {
                    source, entryPremium.Reused, entryPremium.Reads, evidence.RiseSource, evidence.Unavailable,
                    waitedMs = timeProvider.GetElapsedTime(premiumWait).TotalMilliseconds
                };
            var premiumResponse = evidence.Response;
            if (premiumResponse is not null) cycleInputs["premiumResponse"] = premiumResponse;
            if (premiumResponse is { Reject: true })
            {
                var reason = premiumResponse.Reason(selectedOption.TradingSymbol);
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, OptionPremiumResponsePolicy.Rejection, [reason],
                    signal, selectedOption, pricing.EntryPrice, cancellationToken, shadowStructure);
                state.Record(OptionPremiumResponsePolicy.Rejection, true, reason, tradeState.TradesToday,
                    tradeState.RealisedPnl, signalId: signal.SignalId, direction: signal.Direction.ToString(),
                    optionSymbol: selectedOption.TradingSymbol);
                return;
            }
            var executionSignal = signal with
            {
                InstrumentId = selectedOption.InstrumentId,
                Direction = Direction.Buy,
                ProposedEntry = pricing.EntryPrice,
                ProposedStopLoss = protective.StopLoss,
                ProposedTarget = protective.Target,
                RewardToRiskRatio = options.Value.OptionRewardToRiskRatio
            };
            var optionProposal = new PaperOptionExecutionProposal(
                selectedOption.InstrumentId, selectedOption.TradingSymbol,
                selectedOption.Type.ToString(), selectedOption.ExpiryDate,
                selectedOption.StrikePrice, selectedOption.LotSize,
                maximumLots, pricing.EntryPrice,
                protective.StopLoss, protective.Target);
            var decision = admission.RiskDecision!;
            if (decision.Approved && afternoon is not null)
            {
                var skip = NiftyAfternoonEntryPolicy.Reject(evidence.PremiumRise, pricing.EntryPrice,
                    decision, selectedOption.LotSize);
                cycleInputs["niftyAfternoonWarning"] = new
                {
                    afternoon, evidence.PremiumRise, evidence.RiseSource, evidence.Unavailable, decision.RiskAmount,
                    tenLotReferenceLoss = NiftyAfternoonEntryPolicy.ReferenceLoss(pricing.EntryPrice,
                        decision.FinalStopLoss, selectedOption.LotSize),
                    stopDistance = pricing.EntryPrice - decision.FinalStopLoss, skip
                };
                if (skip)
                {
                    const string reason = "Afternoon move near the prior hour's extreme: premium already rose by the stop distance and ten-lot reference risk including costs is at least ₹10,000.";
                    await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                        latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                        relativeVolume, regime, NiftyAfternoonEntryPolicy.Rejection, [reason],
                        signal, selectedOption, pricing.EntryPrice, cancellationToken, shadowStructure);
                    state.Record(NiftyAfternoonEntryPolicy.Rejection, true, reason,
                        tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                        direction: signal.Direction.ToString(), optionSymbol: selectedOption.TradingSymbol);
                    return;
                }
            }
            var approvedAt = timeProvider.GetUtcNow();
            if (decision.Approved)
            {
                // Store only on the immutable proposal, never on the decision or broker request.
                optionProposal = optionProposal with
                {
                    EntryConfidence = EntryConfidenceReview.Intraday("nifty", timeProvider.GetUtcNow(),
                        candleDecisionTime, signal.Direction, shadowStructure, marketStateV2,
                        premiumResponse, pricing.EntryPrice, decision.FinalStopLoss, decision.FinalTarget,
                        decision.ApprovedQuantity, quote.BidPrice, quote.OfferPrice)
                };
            }
            // Shared admission returns whole lots within the cost-inclusive risk budget.
            // Never restore the configured ceiling after it has reduced the approved size.
            await audit.PersistRiskDecisionAsync(signal.SignalId, decision, cancellationToken,
                optionProposal);
            if (!decision.Approved)
            {
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "RiskRejected", decision.RejectionReasons,
                    signal, selectedOption, pricing.EntryPrice, cancellationToken, shadowStructure);
                state.Record("RiskRejected", false, string.Join(" ", decision.RejectionReasons),
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString(), optionSymbol: selectedOption.TradingSymbol,
                    optionType: selectedOption.Type.ToString(), optionExpiry: selectedOption.ExpiryDate,
                    optionStrike: selectedOption.StrikePrice, optionLotSize: selectedOption.LotSize);
                return;
            }

            // OI, option quotes and risk persistence can span another completed candle.
            // Keep the check beside submission. Its raw clock/rows are journaled
            // off the database so replay does not substitute an earlier snapshot.
            cycleTiming.Enter("FinalEntryTiming");
            var finalCheckStartedAt = timeProvider.GetUtcNow();
            var finalBars = Array.Empty<StrategyPriceBar>();
            if (NiftyFinalEntryTimingPolicy.RequiresRefresh(candleDecisionTime,
                    finalCheckStartedAt, latestCandle.IntervalSeconds))
            {
                var completedThrough = finalCheckStartedAt.AddSeconds(-latestCandle.IntervalSeconds);
                finalBars = (await db.Candles.AsNoTracking().Where(value =>
                        value.InstrumentId == instrument.Id && value.Source == latestCandle.Source &&
                        value.IntervalSeconds == latestCandle.IntervalSeconds &&
                        value.OpenTimeUtc >= sessionStart && value.OpenTimeUtc < sessionEnd &&
                        value.OpenTimeUtc <= completedThrough)
                    .OrderByDescending(value => value.OpenTimeUtc).Take(30)
                    .Select(value => new StrategyPriceBar(value.OpenTimeUtc,
                        value.Open, value.High, value.Low, value.Close, value.Volume))
                    .ToArrayAsync(cancellationToken)).OrderBy(value => value.OpenTimeUtc).ToArray();
            }
            if (await EfPaperKillSwitchService.ActiveAsync(db, cancellationToken))
            {
                state.Record("KillSwitchActive", false, "Paper kill switch activated before submission.",
                    tradeState.TradesToday, tradeState.RealisedPnl);
                return;
            }
            var finalCheckedAt = timeProvider.GetUtcNow();
            var finalTiming = NiftyFinalEntryTimingPolicy.Evaluate(candleDecisionTime,
                finalCheckedAt, latestCandle.IntervalSeconds, finalBars, signal.Direction);
            bool InputsChanged() => NiftyRecheck.Changed(RouteChanged(), entryFeed, streamVersion, latest?.Version);
            var finalSourceChanged = InputsChanged();
            cycleInputs["finalEntryTiming"] = new
            {
                NiftyFinalEntryTimingPolicy.Version, decisionAtUtc = candleDecisionTime,
                checkedAtUtc = finalCheckedAt, latestCompletedAtUtc = finalBars.LastOrDefault()?.OpenTimeUtc,
                source = latestCandle.Source, sourceChanged = finalSourceChanged, decision = finalTiming
            };
            var submitAt = timeProvider.GetUtcNow();
            cycleInputs["closeToFinalCheckMs"] = (long)(submitAt - candleDecisionTime).TotalMilliseconds;
            if (!finalSourceChanged && InputsChanged())
            {
                finalSourceChanged = true;
            }
            var receiptExpired = receipt.ReceivedAtUtc > submitAt || submitAt - receipt.ReceivedAtUtc > quoteAgeLimit;
            var opportunityHeld=signal.Opportunity is not {} intent || EntryOpportunityPolicy.AllowsExecution(intent,
                submitAt,finalBars.LastOrDefault()?.Close??latestCandle.Close,finalBars);
            if (NiftyForecastPolicy.Owns(signal.StrategyId) && submitAt >= signal.ExpiresAtUtc)
            {
                state.Record("EntryCutoff", false, "Nifty forecast fill window expired.", tradeState.TradesToday,
                    tradeState.RealisedPnl);
                return;
            }
            if (handoff.Retry?.Matches(signal, selectedOption.InstrumentId, submitAt) == false ||
                handoff.Retry?.Signal?.Opportunity is { } original &&
                !EntryOpportunityPolicy.AllowsExecution(original, submitAt, finalBars.LastOrDefault()?.Close ?? latestCandle.Close, finalBars))
            {
                state.Record("EntryRevalidationRejected", false, "Original Nifty entry no longer valid after the feed recheck.",
                    tradeState.TradesToday, tradeState.RealisedPnl);
                return;
            }
            if (finalSourceChanged || !finalTiming.Permitted || !opportunityHeld || receiptExpired)
            {
                if (NiftyRecheck.CanRetry(finalSourceChanged, finalTiming.Permitted, opportunityHeld, receiptExpired) &&
                    handoff.Request(candleDecisionTime, new(signal, selectedOption.InstrumentId)))
                    lastEvaluatedCandleUtc = null;
                var reasons = finalSourceChanged
                    ? new[] { "Paper provider or stream changed before submission; refresh the entry inputs." }
                    : receiptExpired ? new[] {"The option quote expired before submission."}
                    : !opportunityHeld ? new[] {submitAt > signal.Opportunity!.ExpiresAtUtc
                        ? "The original entry opportunity expired before submission."
                        : "Price left the original entry opportunity's approved area."} : finalTiming.Reasons;
                await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                    latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                    relativeVolume, regime, "EntryRevalidationRejected", reasons,
                    signal, selectedOption, pricing.EntryPrice, cancellationToken, shadowStructure);
                state.Record("EntryRevalidationRejected", false, string.Join(" ", reasons),
                    tradeState.TradesToday, tradeState.RealisedPnl, signalId: signal.SignalId,
                    direction: signal.Direction.ToString(), optionSymbol: selectedOption.TradingSymbol);
                return;
            }

            cycleTiming.Enter("PaperFill");
            var entryWake = scope.ServiceProvider.GetRequiredService<LiveExecutionWakeSignal>();
            var entry = await CommitApprovedEntryAsync(broker, paperControl,
                entryWake, signal.SignalId,
                selectedOption.InstrumentId, decision.ApprovedQuantity, pricing.EntryPrice, cancellationToken);
            if (entry.FilledQuantity > 0 && entry.AverageFillPrice is decimal paid)
                entryWake.Observe(new(signal.SignalId, "NIFTY", "Intraday", selectedOption.TradingSymbol,
                    entry.FilledQuantity, paid, signalAt, entry.UpdatedAtUtc));
            cycleInputs["entryClock"] = new { signalAt, quoteStartedAt, journaledAt, quotedAt,
                receipt.ReceivedAtUtc, receipt.CacheHit, approvedAt, submitAt, paperAt = entry.UpdatedAtUtc,
                candleClose = candleDecisionTime, committedAt = timeProvider.GetUtcNow() };

            await TracePaperProtectionAsync(db, signal.SignalId, instrument.Id, decision.FinalStopLoss,
                entry.FilledQuantity, entry.UpdatedAtUtc, cancellationToken);
            await PersistStrategyEvaluationAsync(db, strategy, instrument.Id, candleDecisionTime,
                latestCandle.Close, openingRangeHigh, openingRangeLow, vwap, fast, slow, atr,
                relativeVolume, regime, "PaperPositionOpened", [], signal, selectedOption,
                entry.AverageFillPrice, cancellationToken, shadowStructure);
            await PersistTradePriceSampleAsync(db, signal.SignalId, selectedOption.InstrumentId,
                entry.AverageFillPrice!.Value, cancellationToken);

            // Supplement the existing signal/evaluation records, never substitute Sensex rules.
            var reasoningCharges = PaperTradingCostModel.CalculateOptionCharges([
                new(PaperOptionTransactionSide.Buy, entry.AverageFillPrice.Value, entry.FilledQuantity),
                new(PaperOptionTransactionSide.Sell, decision.FinalTarget, entry.FilledQuantity)]);
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(new AuditEntry(
                "paper-automation", "NiftyTradeReasoning", "Signal", signal.SignalId.ToString("N"),
                "Versioned observation-only entry evidence; see linked signal/evaluation and exit records.",
                "{}", JsonSerializer.Serialize(new
                {
                    version = "nifty-reasoning-v1", market = "nifty", advisoryOnly = true,
                    entryClock = cycleInputs["entryClock"],
                    signalId = signal.SignalId, signal.StrategyId, signal.StrategyVersion,
                    entryReview = new { setup = signal.StrategyId, regime = regime.Regime.ToString(),
                        configuredLots, lotSize = selectedOption.LotSize, approvedUnits = decision.ApprovedQuantity,
                        plannedRisk = decision.RiskAmount, advisoryFraction = professionalPlan.QuantityFraction },
                    underlyingDirection = signal.Direction.ToString(),
                    supportingReasons = signal.SupportingReasons,
                    invalidatingReasons = signal.InvalidatingReasons,
                    context = new { regime, shadowStructure, vwap, fast, slow, atrPercent = atr,
                        relativeFuturesVolume = relativeVolume, openingRangeHigh, openingRangeLow },
                    location = preQuoteGate.Location, entryQuality, premiumResponse,
                    timing = new { signal.MarketDataTimestampUtc, signal.ExpiresAtUtc,
                        candleDecisionTime, recordedAtUtc = timeProvider.GetUtcNow(),
                        completedBarsSincePriorSameDirectionExit = reentryDecision.CompletedBarsSinceExit,
                        structuralResetObserved = reentryDecision.NewStructureObserved,
                        reentryEvidence = reentryDecision.Reasons,
                        limitation = "Candle-derived setup timing does not measure broker-network latency." },
                    quoteSnapshot = quote,
                    pricingMode = options.Value.PermissivePaperExecution ? "PermissivePaperSimulation" : "ValidatedPaperQuote",
                    option = optionProposal,
                    filledEntry = entry.AverageFillPrice.Value, quantity = entry.FilledQuantity,
                    initialStop = decision.FinalStopLoss, target = decision.FinalTarget,
                    initialPremiumRisk = (entry.AverageFillPrice.Value - decision.FinalStopLoss) * entry.FilledQuantity,
                    plannedNetTargetReward = (decision.FinalTarget - entry.AverageFillPrice.Value) *
                        entry.FilledQuantity - reasoningCharges.Total,
                    estimatedTargetRoundTripCharges = reasoningCharges,
                    exposure = new { existingCapitalExposure, openPositionsBeforeEntry = tradeState.OpenPositions.Count,
                        openUnrealisedPnl },
                    adaptiveDecision, professionalPlan,
                    limitations = "Target reward is a plan, not a forecast; unknown slippage is excluded. " +
                        "Unknown setup age is not inferred. No Sensex thresholds or verdicts are applied. " +
                        "Entry reasons must be compared with later net outcomes."
                }), signal.SignalId.ToString("N"), timeProvider.GetUtcNow()), cancellationToken);

            state.Record("PositionOpen", false,
                NiftyForecastPolicy.Owns(signal.StrategyId)
                    ? $"Paper position opened in {selectedOption.TradingSymbol}; monitoring premium SL and time exit."
                    : $"Paper position opened in {selectedOption.TradingSymbol}; monitoring option premium SL and target.",
                tradeState.TradesToday + 1, tradeState.RealisedPnl, signalId: signal.SignalId,
                direction: Direction.Buy.ToString(), quantity: entry.FilledQuantity,
                entry: entry.AverageFillPrice, stop: decision.FinalStopLoss, target: decision.FinalTarget,
                optionSymbol: selectedOption.TradingSymbol,
                optionType: selectedOption.Type.ToString(), optionExpiry: selectedOption.ExpiryDate,
                optionStrike: selectedOption.StrikePrice, optionLotSize: selectedOption.LotSize,
                currentOptionPrice: entry.AverageFillPrice);
            tradeState = tradeState with
            {
                TradesToday = tradeState.TradesToday + 1,
                Additions = tradeState.Additions + (NiftyForecastPolicy.Owns(signal.StrategyId) ? 1 : 0),
                OpenPositions = [.. tradeState.OpenPositions, new OpenTrade(signal, entry,
                    decision.FinalStopLoss, decision.FinalTarget, entry.FilledQuantity, null, null)]
            };
        }
    }

    internal static async Task<BrokerOrderSnapshot> CommitApprovedEntryAsync(IBrokerGateway gateway,
        IPaperBrokerControl paper, LiveExecutionWakeSignal wake, Guid signalId, Guid instrumentId,
        int quantity, decimal price, CancellationToken token)
    {
        var reference = $"{signalId:N}-ENTRY";
        await gateway.SubmitAsync(new BrokerOrderRequest(reference, instrumentId, Direction.Buy, quantity, price), token);
        var entry = await paper.ProcessNextFillAsync(reference, token);
        if (entry.State != OrderState.Filled)
            throw new InvalidOperationException($"Paper option entry ended in state {entry.State}.");
        wake.Notify();
        return entry;
    }

    private async Task<bool> ManageOpenPositionAsync(IServiceProvider services, RebuiltTradeState tradeState,
        OpenTrade open, decimal price, TimeSpan indiaTime, bool fresh, bool underlyingFresh, bool killSwitchActive,
        Instrument optionInstrument, Guid underlyingInstrumentId, DateTimeOffset sessionStart,
        DateTimeOffset sessionEnd, CancellationToken cancellationToken)
    {
        if (!fresh || price <= 0)
        {
            state.Record("PositionUnmonitored", false,
                "The option bid is unavailable; the paper position remains open and new entries are blocked.",
                tradeState.TradesToday, tradeState.RealisedPnl, 0m, open.Signal.SignalId,
                open.Entry.Direction.ToString(), open.Entry.FilledQuantity,
                open.Entry.AverageFillPrice, open.StopLoss, open.Target,
                optionSymbol: optionInstrument.TradingSymbol,
                optionType: optionInstrument.Type.ToString(), optionExpiry: optionInstrument.ExpiryDate,
                optionStrike: optionInstrument.StrikePrice, optionLotSize: optionInstrument.LotSize,
                currentOptionPrice: price > 0 ? price : null);
            return true;
        }

        cycleTiming.Enter("PositionManualExitCheck");
        var researchDb = services.GetRequiredService<TradingDbContext>();
        var manualExitRequested = await ManualTradeExitRequest.ExistsAsync(researchDb, "nifty",
            open.Signal.SignalId, cancellationToken);
        cycleTiming.Enter("PositionPriceSample");
        await PersistTradePriceSampleAsync(researchDb, open.Signal.SignalId,
            optionInstrument.Id, price, cancellationToken);

        var multiplier = open.Entry.Direction == Direction.Buy ? 1m : -1m;
        var entryPrice = open.AverageEntryPrice;
        if (NiftyForecastPolicy.Owns(open.Signal.StrategyId))
        {
            // The admission target is a planning value only. Never loosen committed protection.
            var stop = await PersistLiveProtectionDesiredAsync(researchDb, open.Signal,
                underlyingInstrumentId, open.Entry.Direction, open.StopLoss, optionInstrument.TickSize,
                open.StopLoss, open.RemainingQuantity, cancellationToken);
            cycleTiming.Enter("PositionExitEvaluation");
            var reason = NiftyForecastPolicy.Exit(price, stop, open.Target, TimeOnly.FromTimeSpan(indiaTime),
                ParseTime(options.Value.ForcedExit), fresh, manualExitRequested, killSwitchActive);
            if (reason != PaperExitReason.None)
                return await CompleteCloseAsync(services, tradeState, open, optionInstrument, price, reason,
                    underlyingFresh, false, new(false, 0m, []), cancellationToken);
            state.Record("PositionOpen", false, "Nifty forecast: premium stop or intraday cutoff.",
                tradeState.TradesToday, tradeState.RealisedPnl, (price-entryPrice)*open.RemainingQuantity,
                open.Signal.SignalId, open.Entry.Direction.ToString(), open.RemainingQuantity, entryPrice,
                stop, open.Target, optionSymbol: optionInstrument.TradingSymbol,
                optionType: optionInstrument.Type.ToString(), optionExpiry: optionInstrument.ExpiryDate,
                optionStrike: optionInstrument.StrikePrice, optionLotSize: optionInstrument.LotSize,
                currentOptionPrice: price);
            return false;
        }
        var exitPlan = ProfessionalExitPolicy.For(ProfessionalExitPolicy.From(open.Signal.Regime));
        cycleTiming.Enter("PositionExtremes");
        var persistedPrices = researchDb.PaperTradePriceSamples.AsNoTracking()
            .Where(value => value.SignalId == open.Signal.SignalId);
        var peakPoint = open.Entry.Direction == Direction.Buy
            ? await persistedPrices.OrderByDescending(value => value.OptionPrice)
                .Select(value => new { value.OptionPrice, value.ObservedAtUtc }).FirstOrDefaultAsync(cancellationToken)
            : await persistedPrices.OrderBy(value => value.OptionPrice)
                .Select(value => new { value.OptionPrice, value.ObservedAtUtc }).FirstOrDefaultAsync(cancellationToken);
        var worstPoint = open.Entry.Direction == Direction.Buy
            ? await persistedPrices.OrderBy(value => value.OptionPrice)
                .Select(value => new { value.OptionPrice, value.ObservedAtUtc }).FirstOrDefaultAsync(cancellationToken)
            : await persistedPrices.OrderByDescending(value => value.OptionPrice)
                .Select(value => new { value.OptionPrice, value.ObservedAtUtc }).FirstOrDefaultAsync(cancellationToken);
        var persistedFavourable = peakPoint?.OptionPrice ?? entryPrice;
        var favourable = favourablePriceBySignal.GetValueOrDefault(open.Signal.SignalId,
            persistedFavourable);
        favourable = open.Entry.Direction == Direction.Buy
            ? Math.Max(favourable, persistedFavourable)
            : Math.Min(favourable, persistedFavourable);
        favourable = open.Entry.Direction == Direction.Buy ? Math.Max(favourable, price) : Math.Min(favourable, price);
        favourablePriceBySignal[open.Signal.SignalId] = favourable;
        cycleTiming.Enter("PositionTrendCheck");
        var invalidation = options.Value.UnderlyingTrendInvalidationEnabled && underlyingFresh
            ? await EvaluateUnderlyingInvalidationAsync(services, open, underlyingInstrumentId,
                sessionStart, sessionEnd, cancellationToken)
            : new UnderlyingTrendInvalidationResult(false, 0m,
                underlyingFresh ? ["Underlying trend invalidation is disabled."] :
                    ["Fresh Nifty data is unavailable; reversal exits fail closed."]);
        var initialRiskPerUnit = Math.Abs(entryPrice - open.StopLoss);
        var favourableMove = (favourable - entryPrice) * multiplier;
        var currentRunnerStructure = underlyingFresh && !invalidation.ShouldExit &&
                                     invalidation.RunnerStructureIntact;
        var runnerPlanAllows = DifferentiatedRunnerPolicy.AllowsTargetExtension(
            exitPlan.ExtendTarget, options.Value.DifferentiatedRunnerEnabled && currentRunnerStructure);
        var differentiatedRunner = DifferentiatedRunnerPolicy.Eligible(
            options.Value.DifferentiatedRunnerEnabled && options.Value.TrailingStopEnabled,
            open.TotalQuantity, open.RemainingQuantity, open.PartialExit is { FilledQuantity: > 0 },
            options.Value.TargetExtensionEnabled && runnerPlanAllows && currentRunnerStructure &&
            open.Signal.Confidence >= options.Value.TargetExtensionMinimumConfidence,
            initialRiskPerUnit > 0m ? favourableMove / initialRiskPerUnit : 0m);
        var effectiveStop = PaperProtectiveStopPolicy.CalculateNetProtected(
            open.Entry.Direction, entryPrice, open.StopLoss, favourable,
            exitPlan, options.Value.BreakEvenEnabled,
            options.Value.TrailingStopEnabled, open.TotalQuantity,
            open.Entry.FilledQuantity, "NSE", differentiatedRunner,
            PaperProtectiveStopPolicy.NiftyMinimumPeakGainLockFraction);
        var unrealised = (price - entryPrice) * open.RemainingQuantity * multiplier;
        cycleTiming.Enter("PositionProtectionSnapshot");
        await PersistProfitProtectionSnapshotAsync(researchDb, open, underlyingInstrumentId,
            price, effectiveStop, peakPoint?.OptionPrice ?? price,
            peakPoint?.ObservedAtUtc ?? timeProvider.GetUtcNow(),
            worstPoint?.OptionPrice ?? price,
            worstPoint?.ObservedAtUtc ?? timeProvider.GetUtcNow(), differentiatedRunner, cancellationToken);

        var reversalProtected = invalidation.ShouldExit && unrealised > 0 &&
                                options.Value.ProtectProfitableConfirmedReversals;
        if (reversalProtected)
        {
            effectiveStop = PaperProtectiveStopPolicy.ProtectReversalProfit(open.Entry.Direction,
                entryPrice, price, effectiveStop, options.Value.ReversalProfitLockFraction);
            invalidation = invalidation with
            {
                ShouldExit = false,
                SupportingEvidence = invalidation.SupportingEvidence
                    .Append($"Profitable reversal protected at {options.Value.ReversalProfitLockFraction:P0} of current premium gain.")
                    .ToArray()
            };
        }

        effectiveStop = await PersistLiveProtectionDesiredAsync(researchDb, open.Signal,
            underlyingInstrumentId, open.Entry.Direction, open.StopLoss, optionInstrument.TickSize, effectiveStop, open.RemainingQuantity, cancellationToken);

        cycleTiming.Enter("PositionExitEvaluation");
        var extendBeyondTarget = options.Value.TargetExtensionEnabled && underlyingFresh &&
                                 runnerPlanAllows &&
                                 !invalidation.ShouldExit &&
                                 (differentiatedRunner || invalidation.DirectionAligned &&
                                  invalidation.Behaviour == SessionBehaviour.Trending) &&
                                 open.Signal.Confidence >= options.Value.TargetExtensionMinimumConfidence;
        var targetReachedForAddOn = open.Entry.Direction == Direction.Buy
            ? price >= open.Target : price <= open.Target;
        var premiumStopBreached = open.Entry.Direction == Direction.Buy
            ? price <= effectiveStop : price >= effectiveStop;
        if (!NiftyMomentumPolicy.Owns(open.Signal.StrategyId) &&
            !premiumStopBreached && extendBeyondTarget && targetReachedForAddOn && open.AddOn is null &&
            open.PartialExit is null && open.Signal.Confidence >= .72m)
        {
            var addOnRiskPerUnit = Math.Max(0m, (price - effectiveStop) * multiplier);
            var addOnDecision = WinnerAddOnPolicy.Evaluate(
                initialRiskPerUnit <= 0m ? 0m : favourableMove / initialRiskPerUnit,
                true, false, initialRiskPerUnit * open.Entry.FilledQuantity,
                addOnRiskPerUnit * optionInstrument.LotSize);
            if (addOnDecision.Permitted && !manualExitRequested)
            {
                using var ownership = await lifecycleGate.EnterAsync(open.Signal.SignalId, cancellationToken);
                if (await broker.GetOrderAsync($"{open.Signal.SignalId:N}-EXIT", cancellationToken) is not null) return false;
                var addOnReference = $"{open.Signal.SignalId:N}-ADDON";
                await broker.SubmitAsync(new(addOnReference, open.Entry.InstrumentId,
                    open.Entry.Direction, optionInstrument.LotSize, price), cancellationToken);
                var addOn = await paperControl.ProcessNextFillAsync(addOnReference, cancellationToken);
                if (addOn.FilledQuantity > 0) liveWake?.Notify();
                ownership.Dispose();
                if (addOn.FilledQuantity > 0)
                    await TracePaperProtectionAsync(researchDb, open.Signal.SignalId, underlyingInstrumentId,
                        effectiveStop, open.RemainingQuantity + addOn.FilledQuantity, addOn.UpdatedAtUtc, cancellationToken);
                await services.GetRequiredService<IAuditWriter>().WriteAsync(new AuditEntry(
                    "paper-automation", "WinnerAddOn", "Signal", open.Signal.SignalId.ToString("N"),
                    "One winner add-on was filled after 1R and confirmed continuation; live mirroring depends on broker execution.",
                    "{}", JsonSerializer.Serialize(new { price, effectiveStop,
                        quantity = optionInstrument.LotSize, addOnDecision.Reasons,
                        liveMirrorCandidate = effectiveStop > .05m }), open.Signal.SignalId.ToString("N"),
                    timeProvider.GetUtcNow()), cancellationToken);
                state.Record("PositionOpen", false,
                    $"Directional winner add-on filled: {addOn.FilledQuantity} units; no losing position was averaged down.",
                    tradeState.TradesToday, tradeState.RealisedPnl, unrealised,
                    open.Signal.SignalId, open.Entry.Direction.ToString(),
                    open.RemainingQuantity + addOn.FilledQuantity, entryPrice,
                    effectiveStop, open.Target, optionSymbol: optionInstrument.TradingSymbol,
                    currentOptionPrice: price);
                return false;
            }
        }
        var exitReason = NiftyOpenPositionDecisionPolicy.ResolveExit(
            open.Entry.Direction, price, effectiveStop, open.Target,
            TimeOnly.FromTimeSpan(indiaTime), ParseTime(options.Value.ForcedExit),
            fresh, extendBeyondTarget, manualExitRequested, killSwitchActive,
            invalidation.ShouldExit, false, false);
        var confirmedFailedSetup = false;
        if (exitReason == PaperExitReason.None && fresh && underlyingFresh &&
            FailedSetupExitPolicy.IsAdverseCandidate(entryPrice, price,
                initialRiskPerUnit, favourable, open.Entry.UpdatedAtUtc,
                timeProvider.GetUtcNow()))
        {
            cycleTiming.Enter("PositionFailureConfirmation");
            var latestUnderlying = await researchDb.MarketObservations.AsNoTracking()
                .Where(value => value.InstrumentId == underlyingInstrumentId && value.Source == DataSource)
                .OrderByDescending(value => value.ReceivedAtUtc).FirstOrDefaultAsync(cancellationToken);
            var intervalSeconds = marketOptions.Value.CandleIntervalSeconds;
            var underlyingBars = await researchDb.Candles.AsNoTracking()
                .Where(value => value.InstrumentId == underlyingInstrumentId && value.Source == DataSource &&
                                value.IntervalSeconds == intervalSeconds && value.OpenTimeUtc >= sessionStart &&
                                value.OpenTimeUtc < sessionEnd)
                .OrderByDescending(value => value.OpenTimeUtc).Take(30)
                .OrderBy(value => value.OpenTimeUtc).ToListAsync(cancellationToken);
            var observedAt = timeProvider.GetUtcNow();
            if (latestUnderlying is not null && latestUnderlying.ReceivedAtUtc <= observedAt &&
                observedAt - latestUnderlying.ReceivedAtUtc <=
                TimeSpan.FromSeconds(marketOptions.Value.MaximumAgeSeconds))
            {
                var completedBars = underlyingBars
                    .Where(value => value.OpenTimeUtc.AddSeconds(value.IntervalSeconds) <= observedAt)
                    .Select(value => new StrategyPriceBar(value.OpenTimeUtc,
                        value.Open, value.High, value.Low, value.Close)).ToArray();
                var failedSetup = FailedSetupExitPolicy.EvaluateForMarket("nifty", open.Signal.StrategyId,
                    open.Signal.Direction,
                    entryPrice, price, initialRiskPerUnit, favourable,
                    open.Entry.UpdatedAtUtc, observedAt,
                    latestUnderlying.Price, latestUnderlying.ReceivedAtUtc, completedBars,
                    intervalSeconds, marketOptions.Value.MaximumAgeSeconds);
                if (failedSetup.ShouldExit)
                {
                    confirmedFailedSetup = true;
                    invalidation = invalidation with
                    {
                        SupportingEvidence = [.. invalidation.SupportingEvidence,
                            .. failedSetup.Reasons]
                    };
                }
            }
        }
        if (confirmedFailedSetup)
            exitReason = NiftyOpenPositionDecisionPolicy.ResolveExit(
                open.Entry.Direction, price, effectiveStop, open.Target,
                TimeOnly.FromTimeSpan(indiaTime), ParseTime(options.Value.ForcedExit),
                fresh, extendBeyondTarget, manualExitRequested, killSwitchActive,
                invalidation.ShouldExit, true, false);
        if (fresh && exitReason == PaperExitReason.None &&
            NiftyMomentumPolicy.TimeLimitReached(open.Signal, timeProvider.GetUtcNow()))
            exitReason = PaperExitReason.ForcedIntradayExit;
        if (exitReason == PaperExitReason.ForcedIntradayExit && options.Value.WeeklyCarryForwardEnabled &&
            !NiftyMomentumPolicy.Owns(open.Signal.StrategyId))
        {
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
                timeProvider.GetUtcNow(), IndiaTimeZone).Date);
            var carry = WeeklyCarryPolicy.Evaluate(new WeeklyCarryInput(localDate,
                    optionInstrument.ExpiryDate, open.Entry.Direction, entryPrice, price,
                    open.Signal.Confidence, invalidation.ShouldExit, killSwitchActive),
                options.Value.WeeklyCarryMaximumDaysToExpiry,
                options.Value.WeeklyCarryMinimumConfidence);
            if (carry.Approved)
                exitReason = NiftyOpenPositionDecisionPolicy.ResolveExit(
                    open.Entry.Direction, price, effectiveStop, open.Target,
                    TimeOnly.FromTimeSpan(indiaTime), ParseTime(options.Value.ForcedExit),
                    fresh, extendBeyondTarget, manualExitRequested,
                    killSwitchActive, invalidation.ShouldExit,
                    confirmedFailedSetup, true);
        }

        cycleTiming.Enter("PositionPartialCheck");
        var partialQuantity = NiftyOpenPositionDecisionPolicy.PartialQuantity(
            open.Entry.Direction, price, entryPrice, open.StopLoss,
            open.TotalQuantity, optionInstrument.LotSize, exitPlan, options.Value.PartialProfitEnabled,
            open.PartialExit is not null, exitReason);
        if (partialQuantity > 0)
        {
            using var ownership = await lifecycleGate.EnterAsync(open.Signal.SignalId, cancellationToken);
            if (await broker.GetOrderAsync($"{open.Signal.SignalId:N}-EXIT", cancellationToken) is not null) return false;
            var partialReference = $"{open.Signal.SignalId:N}-PARTIAL";
            var partialDirection = open.Entry.Direction == Direction.Buy ? Direction.Sell : Direction.Buy;
            await broker.SubmitAsync(new(partialReference, open.Entry.InstrumentId, partialDirection,
                partialQuantity, price), cancellationToken);
            var partialFill = await paperControl.ProcessNextFillAsync(partialReference, cancellationToken);
            if (partialFill.FilledQuantity > 0) liveWake?.Notify();
            ownership.Dispose();
            if (partialFill.FilledQuantity > 0)
                await TracePaperProtectionAsync(researchDb, open.Signal.SignalId, underlyingInstrumentId,
                    effectiveStop, open.RemainingQuantity - partialFill.FilledQuantity, partialFill.UpdatedAtUtc, cancellationToken);
            state.Record("PositionOpen", false,
                $"Partial profit booked on {partialQuantity} units; break-even/trailing protection is active.",
                tradeState.TradesToday, tradeState.RealisedPnl, unrealised, open.Signal.SignalId,
                open.Entry.Direction.ToString(), open.RemainingQuantity - partialQuantity, entryPrice,
                effectiveStop, open.Target, optionSymbol: optionInstrument.TradingSymbol,
                optionType: optionInstrument.Type.ToString(), optionExpiry: optionInstrument.ExpiryDate,
                optionStrike: optionInstrument.StrikePrice, optionLotSize: optionInstrument.LotSize,
                currentOptionPrice: price);
            return false;
        }
        if (exitReason == PaperExitReason.None)
        {
            state.Record(fresh ? "PositionOpen" : "PositionUnmonitored", false,
                fresh ? reversalProtected
                    ? "Confirmed reversal detected; premium profit is protected by a tightened stop."
                    : extendBeyondTarget &&
                      (open.Entry.Direction == Direction.Buy ? price >= open.Target : price <= open.Target)
                        ? "Original target reached; fresh direction-aligned structure remains valid, so runner mode is trailing profit."
                        : "Monitoring premium protection and confirmed Nifty trend invalidation." :
                    "Market data is stale; new entries are blocked and the paper position cannot be repriced.",
                tradeState.TradesToday, tradeState.RealisedPnl, unrealised, open.Signal.SignalId,
                open.Entry.Direction.ToString(), open.RemainingQuantity, entryPrice,
                effectiveStop, open.Target, optionSymbol: optionInstrument.TradingSymbol,
                optionType: optionInstrument.Type.ToString(), optionExpiry: optionInstrument.ExpiryDate,
                optionStrike: optionInstrument.StrikePrice, optionLotSize: optionInstrument.LotSize,
                currentOptionPrice: price);
            return false;
        }

        cycleTiming.Enter("PositionClose");
        return await CompleteCloseAsync(services, tradeState, open, optionInstrument, price, exitReason,
            underlyingFresh, extendBeyondTarget, invalidation, cancellationToken);
    }

    private async Task<bool> CompleteCloseAsync(IServiceProvider services, RebuiltTradeState tradeState,
        OpenTrade open, Instrument optionInstrument, decimal price, PaperExitReason exitReason,
        bool underlyingFresh, bool extendBeyondTarget, UnderlyingTrendInvalidationResult invalidation,
        CancellationToken cancellationToken, GrowwQuote? protectionQuote = null)
    {
        using var ownership = await lifecycleGate.EnterAsync(open.Signal.SignalId, cancellationToken);
        var db = services.GetRequiredService<TradingDbContext>();
        if (await db.PaperTradeResults.AsNoTracking().AnyAsync(x => x.SignalId == open.Signal.SignalId, cancellationToken)) return false;
        // A partial/add-on may have committed while the other lane analysed
        // candles. Reload broker-owned units inside the short lifecycle lease.
        var partial = await broker.GetOrderAsync($"{open.Signal.SignalId:N}-PARTIAL", cancellationToken);
        var addOn = await broker.GetOrderAsync($"{open.Signal.SignalId:N}-ADDON", cancellationToken);
        partial = partial?.State == OrderState.Filled ? partial : null;
        addOn = addOn?.State == OrderState.Filled ? addOn : null;
        open = open with { PartialExit = partial, AddOn = addOn,
            RemainingQuantity = open.Entry.FilledQuantity + (addOn?.FilledQuantity ?? 0) - (partial?.FilledQuantity ?? 0) };
        if (open.RemainingQuantity <= 0) return false;
        var entryPrice = open.AverageEntryPrice;
        var multiplier = open.Entry.Direction == Direction.Buy ? 1m : -1m;
        var exitPlan = ProfessionalExitPolicy.For(ProfessionalExitPolicy.From(open.Signal.Regime));
        var exitReference = $"{open.Signal.SignalId:N}-EXIT";
        var exitDirection = open.Entry.Direction == Direction.Buy ? Direction.Sell : Direction.Buy;
        var exit = await broker.GetOrderAsync(exitReference, cancellationToken);
        if (exit is null)
            exit = await broker.SubmitAsync(new(exitReference, open.Entry.InstrumentId, exitDirection,
                open.RemainingQuantity, price), cancellationToken);
        if (exit.State != OrderState.Filled) exit = await paperControl.ProcessNextFillAsync(exitReference, cancellationToken);
        if (exit.State == OrderState.Filled) liveWake?.Notify();
        var grossPnl = (exit.AverageFillPrice!.Value - entryPrice) *
                       open.RemainingQuantity * multiplier;
        if (open.PartialExit?.AverageFillPrice is { } partialPrice)
            grossPnl += (partialPrice - entryPrice) *
                        open.PartialExit.FilledQuantity * multiplier;
        var transactions = new List<PaperOptionTransaction>
        {
            new(open.Entry.Direction == Direction.Buy ? PaperOptionTransactionSide.Buy :
                PaperOptionTransactionSide.Sell, open.Entry.AverageFillPrice.GetValueOrDefault(),
                open.Entry.FilledQuantity)
        };
        if (open.AddOn?.AverageFillPrice is { } addOnEntryPrice)
            transactions.Add(new(open.AddOn.Direction == Direction.Buy ? PaperOptionTransactionSide.Buy :
                PaperOptionTransactionSide.Sell, addOnEntryPrice, open.AddOn.FilledQuantity));
        if (open.PartialExit?.AverageFillPrice is { } bookedPartialPrice)
            transactions.Add(new(open.Entry.Direction == Direction.Buy ? PaperOptionTransactionSide.Sell :
                PaperOptionTransactionSide.Buy, bookedPartialPrice, open.PartialExit.FilledQuantity));
        transactions.Add(new(exitDirection == Direction.Buy ? PaperOptionTransactionSide.Buy :
            PaperOptionTransactionSide.Sell, exit.AverageFillPrice.Value, open.RemainingQuantity));
        var costs = PaperTradingCostModel.CalculateOptionCharges(transactions);
        var estimatedCosts = costs.Total;
        var pnl = grossPnl - estimatedCosts;
        var reason = exitReason.ToString();
        if (!await db.PaperTradeResults.AnyAsync(value => value.SignalId == open.Signal.SignalId,
                cancellationToken))
        {
            db.PaperTradeResults.Add(new PaperTradeResult(Guid.NewGuid(), open.Signal.SignalId,
                optionInstrument.Id, optionInstrument.TradingSymbol, open.TotalQuantity,
                entryPrice, exit.AverageFillPrice.Value, grossPnl,
                estimatedCosts, JsonSerializer.Serialize(costs), pnl, reason, timeProvider.GetUtcNow()));
            if (protectionQuote is not null)
                db.SystemEvents.Add(new(Guid.NewGuid(), "Information", "FastProtection.nifty",
                    "Existing committed stop crossed on a fresh cached quote", exit.UpdatedAtUtc,
                    JsonSerializer.Serialize(new { open.Signal.SignalId, optionInstrument.TradingSymbol,
                        quote = protectionQuote, exit.UpdatedAtUtc, price, open.RemainingQuantity, reason })));
            await db.SaveChangesAsync(cancellationToken);
        }
        if (protectionQuote is not null)
        {
        }
        ownership.Dispose();
        var writer = services.GetRequiredService<IAuditWriter>();
        await writer.WriteAsync(new AuditEntry("paper-automation", "PaperTradeClosed", "Signal",
            open.Signal.SignalId.ToString("N"), reason, "{}", JsonSerializer.Serialize(new
            {
                entryPrice,
                exitPrice = exit.AverageFillPrice,
                quantity = open.TotalQuantity,
                addOn = open.AddOn is null ? null : new { open.AddOn.AverageFillPrice,
                    open.AddOn.FilledQuantity },
                grossPnl,
                estimatedCosts,
                costBreakdown = costs,
                realisedPnl = pnl,
                targetContinuation = new { enabled = options.Value.TargetExtensionEnabled,
                    entryRegime = open.Signal.Regime.ToString(), eligibleRegime = exitPlan.ExtendTarget,
                    underlyingFresh, behaviour = invalidation.Behaviour.ToString(),
                    directionAligned = invalidation.DirectionAligned,
                    confidence = open.Signal.Confidence,
                    minimumConfidence = options.Value.TargetExtensionMinimumConfidence,
                    confirmedInvalidation = invalidation.ShouldExit, allowed = extendBeyondTarget },
                reversalEvidenceScore = invalidation.EvidenceScore,
                reversalEvidence = invalidation.SupportingEvidence
            }), open.Signal.SignalId.ToString("N"), timeProvider.GetUtcNow()), cancellationToken);
        state.Record("TradeClosed", false, $"Paper trade closed by {reason}; realised P&L {pnl:F2}.",
            tradeState.TradesToday, tradeState.RealisedPnl + pnl);
        return false;
    }

    private async Task<UnderlyingTrendInvalidationResult> EvaluateUnderlyingInvalidationAsync(
        IServiceProvider services, OpenTrade open, Guid underlyingInstrumentId,
        DateTimeOffset sessionStart, DateTimeOffset sessionEnd, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<TradingDbContext>();
        var interval = marketOptions.Value.CandleIntervalSeconds;
        var evaluatedAt = timeProvider.GetUtcNow();
        var completedBefore = evaluatedAt.AddSeconds(-interval);
        var candles = await db.Candles.AsNoTracking().Where(value =>
                value.InstrumentId == underlyingInstrumentId && value.Source == DataSource &&
                value.IntervalSeconds == interval && value.OpenTimeUtc >= sessionStart &&
                value.OpenTimeUtc < sessionEnd && value.OpenTimeUtc <= completedBefore)
            .OrderBy(value => value.OpenTimeUtc).ToListAsync(cancellationToken);
        if (candles.Count < 21)
        {
            return new(false, 0m, ["At least 21 completed Nifty candles are required."]);
        }
        if (evaluatedAt - candles[^1].OpenTimeUtc.AddSeconds(interval) >
            TimeSpan.FromSeconds(interval + marketOptions.Value.MaximumAgeSeconds))
            return new(false, 0m, ["Completed Nifty candles are stale."]);

        var postEntryCompleted = candles.Count(value =>
            value.OpenTimeUtc.AddSeconds(value.IntervalSeconds) > open.Signal.MarketDataTimestampUtc);
        if (postEntryCompleted < 2)
            return new(false, 0m, ["Waiting for two completed Nifty candles after entry."]);

        var closes = candles.Select(value => value.Close).ToArray();
        var bars = candles.Select(value => new StrategyPriceBar(
            value.OpenTimeUtc, value.Open, value.High, value.Low, value.Close)).ToArray();
        return UnderlyingTrendInvalidationPolicy.Evaluate(open.Signal.Direction, bars,
            Ema(closes, 9), Ema(closes, 21), options.Value.MinimumReversalStructureStrength,
            options.Value.RequiredReversalEvidenceCount);
    }

    private async Task CaptureExitResearchAsync(IServiceProvider services,
        TradingDbContext db, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var oldest = now.AddMinutes(-60 - options.Value.ExitResearchMaximumDelayMinutes);
        var trades = await db.PaperTradeResults.AsNoTracking().Where(value =>
                value.ClosedAtUtc >= oldest && value.ClosedAtUtc <= now.AddMinutes(-5))
            .ToListAsync(cancellationToken);
        if (trades.Count == 0) return;

        var gateway = PaperMarketDataGateway.Resolve(services);
        foreach (var trade in trades)
        {
            foreach (var horizon in PaperResearchCadence.PostExitHorizonMinutes)
            {
                var scheduled = trade.ClosedAtUtc.AddMinutes(horizon);
                if (now < scheduled || now > scheduled.AddMinutes(options.Value.ExitResearchMaximumDelayMinutes))
                    continue;
                if (await db.PaperExitFollowUps.AnyAsync(value =>
                        value.TradeResultId == trade.Id && value.HorizonMinutes == horizon,
                        cancellationToken)) continue;

                var instrument = await db.Instruments.AsNoTracking().SingleOrDefaultAsync(value =>
                    value.Id == trade.InstrumentId, cancellationToken);
                if (instrument is null) continue;
                var quote = await gateway.GetQuoteAsync(new GrowwQuoteRequest(
                    instrument.Exchange, "FNO", instrument.TradingSymbol), cancellationToken);
                var observedPrice = quote.BidPrice is > 0 ? quote.BidPrice.Value : quote.LastPrice;
                if (observedPrice <= 0) continue;
                db.PaperExitFollowUps.Add(new PaperExitFollowUp(Guid.NewGuid(), trade.Id,
                    trade.SignalId, horizon, observedPrice,
                    (observedPrice - trade.EntryPrice) * trade.Quantity,
                    (observedPrice - trade.ExitPrice) * trade.Quantity,
                    scheduled, now));
                await db.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private async Task PersistTradePriceSampleAsync(TradingDbContext db, Guid signalId,
        Guid instrumentId, decimal price, CancellationToken cancellationToken)
    {
        if (price <= 0) return;
        var now = timeProvider.GetUtcNow();
        var sampleBucket = PaperTradePriceSample.BucketFor(now);
        if (await db.PaperTradePriceSamples.AsNoTracking().AnyAsync(value =>
                value.SignalId == signalId && value.ObservedBucketUtc == sampleBucket,
                cancellationToken)) return;

        db.PaperTradePriceSamples.Add(new PaperTradePriceSample(Guid.NewGuid(), signalId,
            instrumentId, price, now));
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistProfitProtectionSnapshotAsync(TradingDbContext db, OpenTrade open,
        Guid underlyingInstrumentId, decimal currentPrice, decimal effectiveStop,
        decimal peakPrice, DateTimeOffset peakAtUtc, decimal worstPrice,
        DateTimeOffset worstAtUtc, bool differentiatedRunner, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0,
            TimeSpan.Zero);
        var outcome = $"ProfitProtection:{open.Signal.SignalId:N}:{minute:yyyyMMddHHmm}";
        // This snapshot is stored at the UTC minute encoded in the outcome.
        // Use the existing (market, candle time) index even on the first miss.
        if (await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                value.Market == "nifty" && value.CandleTimeUtc == minute &&
                value.Outcome == outcome, cancellationToken)) return;

        var entry = open.AverageEntryPrice;
        var multiplier = open.Entry.Direction == Direction.Buy ? 1m : -1m;
        var initialRisk = Math.Abs(entry - open.StopLoss);
        var peakGrossPnl = (peakPrice - entry) * open.TotalQuantity * multiplier;
        var worstGrossPnl = (worstPrice - entry) * open.TotalQuantity * multiplier;
        var currentGrossPnl = (currentPrice - entry) * open.TotalQuantity * multiplier;
        var remainingUnrealisedPnl = (currentPrice - entry) * open.RemainingQuantity * multiplier;
        var favourableR = initialRisk <= 0m ? 0m : Math.Max(0m,
            (peakPrice - entry) * multiplier / initialRisk);
        var exitPlan = ProfessionalExitPolicy.For(ProfessionalExitPolicy.From(open.Signal.Regime));
        var estimatedCosts = PaperTradingCostModel.CalculateOptionCharges([
            new(open.Entry.Direction == Direction.Buy ? PaperOptionTransactionSide.Buy :
                PaperOptionTransactionSide.Sell, entry, open.TotalQuantity),
            new(open.Entry.Direction == Direction.Buy ? PaperOptionTransactionSide.Sell :
                PaperOptionTransactionSide.Buy, Math.Max(.05m, effectiveStop), open.TotalQuantity)
        ], "NSE").Total;
        var netBreakEvenStop = PaperProtectiveStopPolicy.ProtectNetProfit(
            open.Entry.Direction, entry, entry, open.Entry.FilledQuantity, estimatedCosts);
        var stage = PaperProtectiveStopPolicy.ProtectionStage(open.Entry.Direction,
            entry, open.StopLoss, effectiveStop, netBreakEvenStop,
            options.Value.TrailingStopEnabled && !differentiatedRunner &&
            favourableR >= exitPlan.BreakEvenTriggerR + exitPlan.TrailDistanceR);
        db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", underlyingInstrumentId,
            minute, outcome, 0m, JsonSerializer.Serialize(new
            {
                signalId = open.Signal.SignalId,
                currentPrice,
                currentGrossPnl,
                remainingUnrealisedPnl,
                initialStop = open.StopLoss,
                effectiveStop,
                protectionStage = stage,
                netBreakEvenStop,
                profitLockTriggerR = exitPlan.ProfitLockTriggerR,
                profitLockArmed = (options.Value.BreakEvenEnabled || options.Value.TrailingStopEnabled) &&
                    favourableR >= exitPlan.ProfitLockTriggerR,
                differentiatedRunner,
                favourableR,
                peakPrice,
                peakGrossPnl,
                peakAtUtc,
                worstPrice,
                worstGrossPnl,
                worstAtUtc,
                grossProfitGiveback = Math.Max(0m, peakGrossPnl - currentGrossPnl),
                observedAtUtc = now
            })));
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task TracePaperProtectionAsync(TradingDbContext db, Guid signalId, Guid underlyingId,
        decimal effectiveStop, int remainingQuantity, DateTimeOffset at, CancellationToken token)
    {
        // Evidence only; the trading worker never reads this outcome to manage orders.
        var audit = new MarketStrategyAudit(Guid.NewGuid(), "nifty", underlyingId, at,
            $"PaperStopSize:{signalId:N}", 0m, JsonSerializer.Serialize(new { effectiveStop, remainingQuantity }));
        try { db.MarketStrategyAudits.Add(audit); await db.SaveChangesAsync(token); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            db.Entry(audit).State = EntityState.Detached;
            LogProtectionTraceUnavailable(logger, signalId, ex.GetType().Name);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Paper protection trace unavailable for {sourceId}: {failureType}.")]
    private static partial void LogProtectionTraceUnavailable(ILogger logger, Guid sourceId, string failureType);

    private async Task<decimal> PersistLiveProtectionDesiredAsync(TradingDbContext db, StrategySignal signal,
        Guid underlyingInstrumentId, Direction direction, decimal initialStop, decimal tickSize, decimal effectiveStop,
        int remainingQuantity, CancellationToken cancellationToken)
    {
        var signalId = signal.SignalId;
        cycleTiming.Enter("PositionProtectionRead");
        var previous = await NiftyProtectionHistory.Latest(db, signalId, signal.MarketDataTimestampUtc)
            .FirstOrDefaultAsync(cancellationToken);
        var recorded = AutomaticLiveExecutionService.TryReadDesiredStop(previous, out var priorStop);
        effectiveStop = PaperProtectiveStopPolicy.ExecutableTrail(direction, effectiveStop,
            recorded ? priorStop : initialStop, tickSize);
        if (recorded && priorStop == effectiveStop) return effectiveStop;
        cycleTiming.Enter("PositionProtectionWrite");
        var outcome = NiftyProtectionHistory.Outcome(signalId);
        var now = timeProvider.GetUtcNow();
        db.MarketStrategyAudits.Add(new MarketStrategyAudit(Guid.NewGuid(),
            TradingMarketCatalog.Nifty.Code, underlyingInstrumentId, now, outcome, 0m,
            JsonSerializer.Serialize(new { signalId, effectiveStop, remainingQuantity, observedAtUtc = now })));
        await db.SaveChangesAsync(cancellationToken);
        liveWake?.Notify();
        return effectiveStop;
    }

    private async Task PersistDeferredDirectionalStopAsync(TradingDbContext db, OpenTrade open,
        Guid underlyingInstrumentId, decimal currentPrice, decimal effectiveStop,
        decimal adverseRiskMultiple, IReadOnlyList<string> reasons,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0,
            TimeSpan.Zero);
        var outcome = $"DirectionalStopDeferred:{open.Signal.SignalId:N}:{minute:yyyyMMddHHmm}";
        if (await db.MarketStrategyAudits.AsNoTracking().AnyAsync(value =>
                value.Market == "nifty" && value.Outcome == outcome, cancellationToken)) return;
        db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", underlyingInstrumentId,
            minute, outcome, open.Signal.Confidence, JsonSerializer.Serialize(new
            {
                signalId = open.Signal.SignalId,
                currentPrice,
                initialStop = open.StopLoss,
                effectiveStop,
                adverseRiskMultiple,
                reasons,
                paperOnly = true,
                observedAtUtc = now
            })));
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<RebuiltTradeState> RebuildTradeStateAsync(TradingDbContext db,
        IReadOnlyList<Signal> signals, DateTimeOffset sessionStart, DateTimeOffset sessionEnd,
        CancellationToken cancellationToken)
    {
        var open = new List<OpenTrade>();
        var count = 0;
        var onsets = 0;
        var pullbacks = 0;
        int additions = 0, forecasts = 0;
        DateTimeOffset? lastAdditionalExit = null;
        var realised = 0m;
        var closedToday = new List<(DateTimeOffset ExitAtUtc, decimal NetPnl)>();
        foreach (var row in signals.OrderBy(value => value.MarketDataTimestampUtc))
        {
            var entry = await broker.GetOrderAsync($"{row.Id:N}-ENTRY", cancellationToken);
            if (entry?.State != OrderState.Filled) continue;
            var signal = ToStrategySignal(row);
            if (row.MarketDataTimestampUtc >= sessionStart && row.MarketDataTimestampUtc < sessionEnd)
            {
                count++;
                var setup = StrategyEvaluationContext.SetupId(signal.StrategyId);
                if (setup == NiftyMomentumPolicy.Primary) onsets++;
                if (setup == NiftyMomentumPolicy.Pullback) pullbacks++;
                if (NiftyForecastPolicy.Owns(signal.StrategyId)) additions++;
                if (setup == NiftyForecastPolicy.Forecast) forecasts++;
            }
            var addOn = await broker.GetOrderAsync($"{row.Id:N}-ADDON", cancellationToken);
            if (addOn?.State != OrderState.Filled) addOn = null;
            var exit = await broker.GetOrderAsync($"{row.Id:N}-EXIT", cancellationToken);
            if (exit?.State == OrderState.Filled)
            {
                var multiplier = entry.Direction == Direction.Buy ? 1m : -1m;
                var partial = await broker.GetOrderAsync($"{row.Id:N}-PARTIAL", cancellationToken);
                var totalQuantity = entry.FilledQuantity + (addOn?.FilledQuantity ?? 0);
                var averageEntry = ((entry.AverageFillPrice!.Value * entry.FilledQuantity) +
                    (addOn?.AverageFillPrice.GetValueOrDefault() ?? 0m) *
                    (addOn?.FilledQuantity ?? 0)) / totalQuantity;
                var grossPnl = (exit.AverageFillPrice!.Value - averageEntry) *
                               exit.FilledQuantity * multiplier;
                if (partial?.State == OrderState.Filled && partial.AverageFillPrice is { } bookedPrice)
                    grossPnl += (bookedPrice - averageEntry) *
                                partial.FilledQuantity * multiplier;
                if (row.MarketDataTimestampUtc >= sessionStart && row.MarketDataTimestampUtc < sessionEnd)
                {
                    var transactions = new List<PaperOptionTransaction>
                    {
                        new(entry.Direction == Direction.Buy ? PaperOptionTransactionSide.Buy :
                            PaperOptionTransactionSide.Sell, entry.AverageFillPrice.Value,
                            entry.FilledQuantity)
                    };
                    if (addOn?.AverageFillPrice is { } addOnPrice)
                        transactions.Add(new(addOn.Direction == Direction.Buy ?
                            PaperOptionTransactionSide.Buy : PaperOptionTransactionSide.Sell,
                            addOnPrice, addOn.FilledQuantity));
                    if (partial?.State == OrderState.Filled && partial.AverageFillPrice is { } partialPrice)
                        transactions.Add(new(partial.Direction == Direction.Buy ?
                            PaperOptionTransactionSide.Buy : PaperOptionTransactionSide.Sell,
                            partialPrice, partial.FilledQuantity));
                    transactions.Add(new(exit.Direction == Direction.Buy ? PaperOptionTransactionSide.Buy :
                        PaperOptionTransactionSide.Sell, exit.AverageFillPrice.Value,
                        exit.FilledQuantity));
                    var netPnl = grossPnl - PaperTradingCostModel.CalculateOptionCharges(transactions).Total;
                    realised += netPnl;
                    closedToday.Add((exit.UpdatedAtUtc, netPnl));
                    if (NiftyForecastPolicy.Owns(signal.StrategyId) &&
                        (lastAdditionalExit is null || exit.UpdatedAtUtc > lastAdditionalExit))
                        lastAdditionalExit = exit.UpdatedAtUtc;
                }
            }
            else
            {
                var risk = await db.RiskDecisions.AsNoTracking()
                    .SingleOrDefaultAsync(value => value.SignalId == row.Id, cancellationToken);
                var protective = ParseProtectivePrices(risk?.SnapshotJson,
                    signal.ProposedStopLoss, signal.ProposedTarget);
                var partial = await broker.GetOrderAsync($"{row.Id:N}-PARTIAL", cancellationToken);
                var remaining = entry.FilledQuantity + (addOn?.FilledQuantity ?? 0) -
                    (partial?.State == OrderState.Filled ? partial.FilledQuantity : 0);
                if (remaining > 0)
                    open.Add(new OpenTrade(signal, entry, protective.StopLoss, protective.Target,
                        remaining, partial?.State == OrderState.Filled ? partial : null, addOn));
            }
        }
        var orderedClosed = closedToday.OrderBy(value => value.ExitAtUtc).ToArray();
        var consecutiveLosses = orderedClosed.Reverse().TakeWhile(value => value.NetPnl < 0).Count();
        var lastLossAtUtc = orderedClosed.Where(value => value.NetPnl < 0)
            .Select(value => (DateTimeOffset?)value.ExitAtUtc).LastOrDefault();
        return new(count, realised, consecutiveLosses, lastLossAtUtc, open,
            onsets, pullbacks, orderedClosed.Length == 0 ? null : orderedClosed[^1].ExitAtUtc,
            additions, forecasts, lastAdditionalExit);
    }

    private static async Task<IReadOnlyList<Signal>> LoadSessionSignalsAsync(TradingDbContext db,
        Guid instrumentId, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        return await db.Signals.AsNoTracking().Where(value => value.InstrumentId == instrumentId &&
            value.MarketDataTimestampUtc >= start && value.MarketDataTimestampUtc < end)
            .ToListAsync(token);
    }

    internal sealed record ReadinessCounts(int Spot, bool PriorClose, string? Future, int Futures);
    private sealed record ReadinessRequest(Guid Instrument, string Source, DateTimeOffset Session,
        DateTimeOffset End, DateOnly Date, int Interval);
    private sealed record DisplayReadiness(ReadinessRequest Request, ReadinessCounts Counts, DateTimeOffset At);
    private volatile ReadinessRequest? requestedCounts;
    private volatile DisplayReadiness? displayCounts;

    internal static IQueryable<ReadinessCounts> ReadinessQuery(TradingDbContext db,
        Guid indexInstrumentId, string source, DateTimeOffset sessionStart, DateTimeOffset sessionEnd,
        DateOnly date, int interval)
    {
        var bars = db.Candles.AsNoTracking().Where(c => c.Source == source &&
            c.IntervalSeconds == interval && c.OpenTimeUtc >= sessionStart && c.OpenTimeUtc < sessionEnd);
        var futureQuery = db.Instruments.AsNoTracking().Where(i => i.Exchange == "NSE" &&
            i.Type == InstrumentType.Future && i.TradingSymbol.StartsWith("NIFTY") &&
            i.IsActive && i.ExpiryDate >= date).OrderBy(i => i.ExpiryDate).ThenBy(i => i.TradingSymbol);
        return db.Instruments.AsNoTracking().Where(i => i.Id == indexInstrumentId)
            .Select(i => new ReadinessCounts(
                bars.Count(c => c.InstrumentId == i.Id),
                db.Candles.Any(c => c.InstrumentId == i.Id && c.OpenTimeUtc < sessionStart),
                futureQuery.Select(f => f.TradingSymbol).FirstOrDefault(),
                futureQuery.Select(f => bars.Count(c => c.InstrumentId == f.Id)).FirstOrDefault()));
    }

    private async Task RunReadinessLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), timeProvider);
        while (await timer.WaitForNextTickAsync(token))
        {
            var request = requestedCounts;
            var previous = displayCounts;
            if (request is null || previous?.Request == request &&
                timeProvider.GetUtcNow() - previous.At < TimeSpan.FromSeconds(15)) continue;
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromSeconds(3));
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var row = await ReadinessQuery(db, request.Instrument, request.Source, request.Session,
                    request.End, request.Date, request.Interval).SingleAsync(budget.Token);
                displayCounts = new(request, row, timeProvider.GetUtcNow());
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                displayCounts = null;
                LogReadinessFailure(logger, ex);
                await Task.Delay(TimeSpan.FromSeconds(15), timeProvider, token);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nifty display counts unavailable; trading checks remain independent.")]
    private static partial void LogReadinessFailure(ILogger logger, Exception exception);

    private void UpdateReadiness(Guid indexInstrumentId, DateTimeOffset sessionStart, DateTimeOffset sessionEnd,
        DateTimeOffset now, DateTimeOffset indiaNow, bool killSwitchActive, bool fresh)
    {
        var request = new ReadinessRequest(indexInstrumentId, DataSource, sessionStart, sessionEnd,
            DateOnly.FromDateTime(indiaNow.Date), marketOptions.Value.CandleIntervalSeconds);
        requestedCounts = request;
        var snapshot = displayCounts;
        var counts = snapshot?.Request == request && now - snapshot.At <= TimeSpan.FromSeconds(30)
            ? snapshot.Counts : new ReadinessCounts(0, false, null, 0);
        var indexCount = counts.Spot;
        var priorClose = counts.PriorClose;
        var future = counts.Future;
        var futureCount = counts.Futures;
        var localTime = TimeOnly.FromTimeSpan(indiaNow.TimeOfDay);
        var start = ParseTime(options.Value.EntryWindowStart);
        var cutoff = ParseTime(options.Value.EntryCutoff);
        var futuresDetail = future is null
            ? "Nifty futures instrument not synchronised"
            : localTime < new TimeOnly(9, 15)
                ? $"Market opens at 09:15 IST; {future} confirmation will then build"
                : $"{future}: {futureCount}/{options.Value.MinimumFuturesConfirmationCandles} candles";
        state.RecordReadiness([
            new("index", "Nifty spot feed", indexCount > 0,
                indexCount > 0 ? $"{indexCount} completed candles" : "Waiting for spot candles"),
            new("history", "Previous-session context", priorClose,
                priorClose ? "Previous close available" : "Historical backfill pending"),
            new("future", "Nifty futures confirmation",
                futureCount >= options.Value.MinimumFuturesConfirmationCandles,
                futuresDetail),
            new("freshness", "Live data freshness", fresh,
                fresh ? "Latest Nifty quote is current" : "Live Nifty quote is stale"),
            new("window", "Entry window", IndexEntryWindowPolicy.AllowsEntry(localTime, start, cutoff),
                $"{options.Value.EntryWindowStart}–{(cutoff < IndexEntryWindowPolicy.LastEntryCutoff ? cutoff : IndexEntryWindowPolicy.LastEntryCutoff):HH:mm} IST"),
            new("risk", "Risk controls", !killSwitchActive,
                killSwitchActive ? "Kill switch active" : "Kill switch clear")
        ]);
    }

    private static StrategySignal ToStrategySignal(Signal value)
        => NiftySignalRecoveryPolicy.Recover(value);

    private static (decimal StopLoss, decimal Target) ParseProtectivePrices(
        string? snapshotJson, decimal fallbackStop, decimal fallbackTarget)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return (fallbackStop, fallbackTarget);
        using var document = JsonDocument.Parse(snapshotJson);
        var root = document.RootElement;
        var stop = root.TryGetProperty("finalStopLoss", out var stopElement)
            ? stopElement.GetDecimal() : fallbackStop;
        var target = root.TryGetProperty("finalTarget", out var targetElement)
            ? targetElement.GetDecimal() : fallbackTarget;
        return (stop, target);
    }

    private async Task PersistStrategyEvaluationAsync(TradingDbContext db,
        ITradingStrategy strategy, Guid instrumentId, DateTimeOffset candleTimeUtc,
        decimal currentPrice, decimal openingRangeHigh, decimal openingRangeLow,
        decimal vwap, decimal fastEma, decimal slowEma, decimal atrPercent,
        decimal relativeFuturesVolume, MarketRegimeResult regime, string outcome,
        IReadOnlyList<string> failedConditions, StrategySignal? signal,
        NiftyOptionContractCandidate? option, decimal? optionPremium,
        CancellationToken cancellationToken,
        MarketStructureQualitySnapshot? shadowStructure = null)
    {
        var recordedStrategyId = signal?.StrategyId ?? strategy.StrategyId;
        var recordedStrategyVersion = signal?.StrategyVersion ?? strategy.Version;
        // Keep every decision stage: the unique evaluation row retains only the first stage.
        var auditOutcome = $"EntryStage:{outcome}";
        if (signal != null && outcome != "PaperPositionOpened" &&
            cycleInputs.GetValueOrDefault("entryRejections") is List<string> rejected)
            rejected.Add($"{signal.StrategyId} {(signal.Direction == Direction.Buy ? "CE" : "PE")}: {outcome}. {string.Join(" ", failedConditions)}");
        if (!await db.MarketStrategyAudits.AnyAsync(value => value.Market == "nifty" &&
                value.CandleTimeUtc == candleTimeUtc && value.Outcome == auditOutcome, cancellationToken))
        {
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), "nifty", instrumentId,
                candleTimeUtc, auditOutcome, signal?.Confidence ?? 0m,
                JsonSerializer.Serialize(new { strategy = recordedStrategyId, outcome, reasons = failedConditions,
                    signalId = signal?.SignalId, observedAtUtc = timeProvider.GetUtcNow() })));
            await db.SaveChangesAsync(cancellationToken);
        }
        if (await db.StrategyEvaluations.AnyAsync(value =>
                value.StrategyCode == recordedStrategyId &&
                value.InstrumentId == instrumentId &&
                value.CandleTimeUtc == candleTimeUtc, cancellationToken))
            return;

        var evaluation = new StrategyEvaluation(Guid.NewGuid(), recordedStrategyId,
            recordedStrategyVersion, instrumentId, candleTimeUtc, currentPrice, openingRangeHigh,
            openingRangeLow, vwap, fastEma, slowEma, atrPercent, relativeFuturesVolume,
            regime.Regime, regime.DirectionalBias, regime.Confidence, outcome,
            JsonSerializer.Serialize(failedConditions), signal?.SignalId,
            option?.TradingSymbol, option?.Type.ToString(), option?.ExpiryDate,
            option?.StrikePrice, optionPremium, timeProvider.GetUtcNow(),
            shadowStructure?.State.ToString(), shadowStructure?.TrendQuality,
            shadowStructure?.WouldPermit,
            shadowStructure is null ? null : JsonSerializer.Serialize(shadowStructure.Reasons));
        db.StrategyEvaluations.Add(evaluation);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation,
                 ConstraintName: "IX_strategy_evaluations_StrategyCode_InstrumentId_CandleTimeUtc" })
        {
            // Concurrent cycles may persist the same completed-candle decision. The
            // database uniqueness boundary is authoritative and the duplicate is not a
            // failed trading cycle.
            db.Entry(evaluation).State = EntityState.Detached;
        }
    }

    private static void RecordPortfolioRisk(PaperAutomationState automationState,
        RebuiltTradeState tradeState, decimal maximumDailyLoss, bool reconciliationHealthy)
    {
        var marks = automationState.GetCurrent().ActivePositionMarks ?? [];
        var unrealised = marks.Sum(mark => mark.UnrealisedPnl.GetValueOrDefault());
        automationState.RecordPortfolioRisk(
            tradeState.OpenPositions.Count,
            tradeState.OpenPositions.Sum(open =>
                open.AverageEntryPrice * open.RemainingQuantity),
            tradeState.OpenPositions.Sum(open =>
                Math.Abs(open.AverageEntryPrice - open.StopLoss) *
                open.RemainingQuantity),
            Math.Max(0m, -(tradeState.RealisedPnl + Math.Min(0m, unrealised))),
            maximumDailyLoss,
            marks.Count(mark => !mark.QuoteAvailable),
            reconciliationHealthy);
    }

    private static decimal Ema(decimal[] values, int period)
    {
        var multiplier = 2m / (period + 1m);
        var result = values[0];
        for (var index = 1; index < values.Length; index++)
            result = (values[index] - result) * multiplier + result;
        return result;
    }

    private static TimeOnly ParseTime(string value) => TimeOnly.ParseExact(value, "HH:mm");
    private static DateTimeOffset ToUtc(DateTime date, TimeOnly time) =>
        new DateTimeOffset(date.Year, date.Month, date.Day, time.Hour, time.Minute, 0,
            IndiaTimeZone.GetUtcOffset(date)).ToUniversalTime();
    private static Guid DeterministicSessionId(DateOnly date)
    {
        var bytes = new byte[16];
        BitConverter.GetBytes(date.DayNumber).CopyTo(bytes, 0);
        bytes[15] = 7;
        return new Guid(bytes);
    }

    private static TimeZoneInfo FindIndiaTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
    }

    private sealed record OpenTrade(StrategySignal Signal, BrokerOrderSnapshot Entry,
        decimal StopLoss, decimal Target, int RemainingQuantity, BrokerOrderSnapshot? PartialExit,
        BrokerOrderSnapshot? AddOn)
    {
        public int TotalQuantity => Entry.FilledQuantity + (AddOn?.FilledQuantity ?? 0);
        public decimal AverageEntryPrice
        {
            get
            {
                var addOnValue = AddOn?.AverageFillPrice is { } price
                    ? price * AddOn.FilledQuantity : 0m;
                return (Entry.AverageFillPrice!.Value * Entry.FilledQuantity + addOnValue) /
                       TotalQuantity;
            }
        }
    }
    private sealed record RebuiltTradeState(int TradesToday, decimal RealisedPnl,
        int ConsecutiveLosses, DateTimeOffset? LastLossAtUtc, IReadOnlyList<OpenTrade> OpenPositions,
        int Onsets, int Pullbacks, DateTimeOffset? LatestExit, int Additions, int Forecasts,
        DateTimeOffset? LastAdditionalExit);

    [LoggerMessage(Level = LogLevel.Error, Message = "Automated paper-trading cycle failed.")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Nifty evaluation latency: evaluation {EvaluationMs} ms, final evidence {EvidenceMs} ms, longest stage {Stage}.")]
    private static partial void LogEvaluationLatency(ILogger logger, string stage, long evaluationMs, long evidenceMs);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Optional paper reversal-exit research capture failed; trading continues.")]
    private static partial void LogExitResearchCaptureFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Live option quote failed for active paper position {TradingSymbol}.")]
    private static partial void LogPositionQuoteFailed(ILogger logger, string tradingSymbol,
        Exception exception);
}
