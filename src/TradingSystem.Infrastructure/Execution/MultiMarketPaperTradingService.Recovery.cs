using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class MultiMarketPaperTradingService
{
    internal sealed record PeerClose(Guid Instrument, DateTimeOffset? Open, decimal? Price);

    // Pick the same single active index before joining. An empty response means
    // the instrument is missing. A null close means it exists but has no rows
    // on this provider yet, so the normal bounded confirmation may still retry.
    internal static Task<PeerClose[]> PeerClosesAsync(TradingDbContext db, string source,
        DateTimeOffset end, CancellationToken token)
    {
        var market = TradingMarketCatalog.Nifty;
        var peer = EfTradingWorkspaceReader.ScopeInstrumentQuery(db.Instruments.AsNoTracking(), market)
            .Where(x => x.TradingSymbol == market.UnderlyingSymbol).Select(x => x.Id).Take(1);
        var start = end.AddMinutes(-16);
        var candles = db.Candles.AsNoTracking().Where(c => c.IntervalSeconds == 60 &&
            c.Source == source && c.OpenTimeUtc >= start && c.OpenTimeUtc < end);
        return (from id in peer
                join c in candles on id equals c.InstrumentId into matching
                from c in matching.DefaultIfEmpty()
                select new PeerClose(id, (DateTimeOffset?)c.OpenTimeUtc, (decimal?)c.Close))
            .ToArrayAsync(token);
    }

    // Owned only by the serial Sensex entry lane. Neither management loop waits for an entry.
    private (DateOnly Day, DateOnly Expiry, string Source, string Peer, long Generation)? recoverySession;
    private SensexContinuationEngine? recoveryEngine;
    private SensexContinuationFeed.Binding? confirmedContract;
    private readonly CloseRecoveryGate closeRecovery = new();
    private long? streamReference;
    private sealed class InputTiming
    {
        public int EnterMs { get; init; }
        public int? ReferenceMs { get; set; }
        public int? OptionsMs { get; set; }
        public int? LeadersMs { get; set; }
        public string[]? WaitingOnStocks { get; set; }
        public int SnapshotMs { get; set; }
        public int Waits { get; set; }
        public int StrikeRechecks { get; set; }
        public Dictionary<int,string>? OptionRepairs { get; set; }
        public SensexContinuationFeed.CloseReport? OptionBatch { get; set; }
        public int[]? ReadStrikes { get; set; }
        public int[]? UnavailableStrikes { get; set; }
        public Dictionary<int,int>? HistoryShortfalls { get; set; }
        public bool RouteChanged { get; set; }
        public bool WaitingForInputs { get; set; }
    }
    private InputTiming? inputTiming;
    private sealed record ComparisonRetry(DateTimeOffset Close, SensexContinuationFeed Feed,
        SensexContinuationFeed.Panel Original, HashSet<int> Keys, SensexContinuationEngine Evaluator,
        SensexContinuationEngine Snapshot, string Cash, string Peer)
    {
        public bool Ready(DateTimeOffset close, SensexContinuationEngine? engine) =>
            Close == close && ReferenceEquals(engine, Evaluator) && Feed.ComparisonReady(Close, Original, Keys);
    }
    private ComparisonRetry? comparisonRetry;

    // Only after the normal first import, and only for one missing completed
    // minute. The shared gate bounds retries even if the preferred route flips.
    internal sealed class CloseRecoveryGate
    {
        private readonly NiftyClosedMinuteRefresh gate = new(retrySeconds: 6);
        internal bool Due(DateTimeOffset now, DateTimeOffset latest, string source)
        {
            var close = NiftyClosedMinuteRefresh.CloseAt(now);
            return source is ("Groww" or "Upstox") && latest == close.AddMinutes(-2) &&
                now >= close.AddSeconds(3) && now < close.AddSeconds(12) && gate.Begin(now, source);
        }
    }

    // Use the same native importer as the normal minute worker. Never combine
    // an Upstox minute with a Groww session, or build OHLC from sampled prices.
    internal async Task<Candle?> RecoverSensexCloseAsync(TradingDbContext db, Instrument underlying,
        string source, DateTimeOffset now, CancellationToken token)
    {
        const string market = "sensex";
        var end = NiftyClosedMinuteRefresh.CloseAt(now);
        var expected = end.AddMinutes(-1);
        var symbol = underlying.GrowwSymbol;
        bool StillCurrent() => PaperDataSource.Of(gateway, market) == source &&
            NiftyClosedMinuteRefresh.CloseAt(timeProvider.GetUtcNow()) == end;
        if (underlying.Exchange != "BSE" || underlying.Type != InstrumentType.Index ||
            underlying.TradingSymbol != "SENSEX" || string.IsNullOrWhiteSpace(symbol) || !StillCurrent()) return null;

        var row = db.Candles.AsNoTracking().Where(c => c.InstrumentId == underlying.Id &&
            c.Source == source && c.IntervalSeconds == 60 && c.OpenTimeUtc == expected);
        if (await row.SingleOrDefaultAsync(token) is { } ready) return ready;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
        var request = new GrowwHistoricalCandleRequest("BSE", "CASH", symbol, expected, end, "1minute");
        try
        {
            var read = gateway is PaperMarketDataGateway paper
                ? paper.ReadMissingSensexCloseAsync(source, request, deadline.Token)
                : gateway.GetHistoricalCandlesAsync(request, deadline.Token);
            var history = await read.WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (history.Source == source && history.IntervalInMinutes == 1 && StillCurrent())
            {
                // A timed-out insert must not leave a tracked candle behind for
                // an unrelated later SaveChanges in the entry transaction.
                await using var scope = scopeFactory.CreateAsyncScope();
                var writer = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                await new GrowwHistoricalCandleImporter(writer).ImportAsync(
                    underlying, history, now, deadline.Token, expected, end);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is OperationCanceledException or
            TimeoutException or HttpRequestException or GrowwApiException or InvalidDataException or
            System.Text.Json.JsonException or FormatException)
        {
            // The normal importer can still have won the race. Do not reset
            // the decision cursor, change the provider, or consume a later bar.
            await evidenceRecorder.RecordAsync(market, "regular", "SensexClosedMinuteRepair",
                "CloseRepairUnavailable", "Closed Sensex minute unavailable on the selected feed.",
                timeProvider.GetUtcNow(), new { source, expected, failure = ex.GetType().Name }, token);
        }
        return StillCurrent() ? await row.SingleOrDefaultAsync(token) : null;
    }

    internal sealed record RecoveryWatch(SensexContinuationFeed Feed, SensexContinuationFeed.Panel Panel,
        SensexContinuationFeed.Binding Binding, SensexContinuationEngine Engine, EntryPlan Plan)
    {
        internal SensexContinuationEngine? Confirmation { get; init; }
        internal SensexContinuationEngine? BeforeSignal { get; init; }
        internal SensexContinuationFeed.Binding? OriginalBinding { get; init; }
        internal EntryPlan? OriginalPlan { get; init; }
        internal RecoveryWatch? Early { get; init; }
        internal long? IndexVersion { get; init; }
        internal long? PeerVersion { get; init; }
        internal Instrument Contract => Binding.Instrument;
        internal async Task<SensexContinuationFeed.Fill?> WatchSignalAsync(
            SensexContinuationFeed.WatchTrace trace, CancellationToken token)
        {
            var primary = Feed.WatchAsync(Panel, Binding, Engine, Plan, token, trace);
            if (Early == null || ReferenceEquals(Early.Engine, Engine))
            {
                await primary;
                return Early == null ? null : trace.Signal;
            }
            // Observe both books through the same deadline. The selected strike can
            // dip first, but its first valid crossing must not predate the signal.
            var other = new SensexContinuationFeed.WatchTrace();
            var secondary = Feed.WatchAsync(Panel, Early.Binding, Early.Engine, Early.Plan, token, other);
            await Task.WhenAll(primary, secondary);
            if (other.ScheduledWait > trace.ScheduledWait) trace.ScheduledWait = other.ScheduledWait;
            var offer = await secondary;
            if (trace.Signal is not { } signal || offer == null || offer.Generation != signal.Generation) return null;
            if (offer.Intent.At >= signal.Intent.At) return offer;
            if (Engine.RestartFirstRebound(signal.Intent, offer.Intent) is not { } restarted) return null;
            var retry = new SensexContinuationFeed.WatchTrace();
            var fresh = await Feed.WatchAsync(Panel, Early.Binding, restarted, Early.Plan, token, retry);
            trace.ScheduledWait += retry.ScheduledWait;
            return fresh?.Generation == signal.Generation && fresh.Intent.At > signal.Intent.At ? fresh : null;
        }

        internal SensexEntrySelection Select(decimal confidence)
        {
            var direction = Plan.Setup.Side > 0 ? Direction.Buy : Direction.Sell;
            return new(new(direction, confidence, SensexContinuationEngine.Strategy,
                [FormattableString.Invariant($"Option recovery: {Contract.TradingSymbol}, setup minute {Plan.Setup.Minute}, head {Plan.Setup.Kind}, rank {Plan.Setup.Score:F3}."),
                 Plan.Stage switch
                 {
                     RecoveryStage.Signal when Early != null => FormattableString.Invariant($"First rebound eligible on {Early.Contract.TradingSymbol} at or below {Early.Plan.Ceiling:F2}; otherwise recheck next minute."),
                     RecoveryStage.Signal => FormattableString.Invariant($"Signal only: require a rebound offer at or below {Plan.Ceiling:F2}."),
                     RecoveryStage.OpeningOffer => $"Signal strike {Plan.SignalStrike}: require the first fresh opening offer.",
                     _ => FormattableString.Invariant($"Signal strike {Plan.SignalStrike}: require a new dip and rebound at or below {Plan.Ceiling:F2}.")
                 }]),
                true, false, null, null);
        }
    }

    private async Task<(SensexEntrySelection Selection, RecoveryWatch? Watch)> SelectRecoveryAsync(
        IServiceProvider services, StrategyPriceBar[] bars, DateOnly day, string source,
        decimal confidence, CancellationToken token, long? streamGeneration = null,
        SensexContinuationEngine? beforeSignal = null, bool canYield = true,
        Func<Task, Task>? joinPendingCharts = null, ComparisonRetry? retry = null)
    {
        streamReference = null;
        inputTiming = null;
        const string id = SensexContinuationEngine.Strategy;
        static (SensexEntrySelection, RecoveryWatch?) Skip(string reason) =>
            (new(new(null, 0, id, [reason]), false, false, null, null), null);
        var model = ContinuationForecast.Packaged;
        if (!model.Supports(day)) return Skip("No dated Sensex forecast covers this session.");
        var open = IndexEntrySession.Start(day);
        var end = bars[^1].OpenTimeUtc.AddMinutes(1);
        var r = (int)(end - open).TotalMinutes;
        if (r is < 16 or >= 345) return Skip("Waiting for the regular 16-minute context or outside entry hours.");
        int Offset() => (int)(timeProvider.GetUtcNow() - end).TotalMilliseconds;
        inputTiming = new() { EnterMs = Offset(), WaitingForInputs = true };
        var cash = bars.Where(b => b.OpenTimeUtc >= open).ToArray();
        if (cash.Length != r || cash.Where((b, j) => b.OpenTimeUtc != open.AddMinutes(j)).Any())
            return Skip("Sensex session has missing or misaligned cash candles.");
        var feed = services.GetRequiredService<SensexContinuationFeed>();
        var history = services.GetService<UpstoxPaperDataClient>();
        void RequestClose(int strike, SensexContinuationFeed.Panel? snapshot)
        {
            if (history is { Enabled: true })
                _ = feed.RepairAsync(end, strike, snapshot, history.ReadOptionCloseAsync, token);
        }
        var leaders = services.GetRequiredService<PeerTurnVolumeCache>();
        var peer = PaperDataSource.Of(gateway, "nifty");
        Guid? referenceId = null;
        var closes = new double[r];
        // Publication of the two indices and the option strip is not atomic.
        // Allow a short hand-off, while preserving the true opening prints in the feed.
        SensexContinuationFeed.Panel? panel;
        Dictionary<string, double[]> stocks;
        var lastOpen = end.AddMinutes(-1);
        DateTimeOffset nextQuery = default;
        var commit = decisionFeed?.PeerCommit(peer, end);
        do
        {
            if (commit?.IsCompleted == true)
            {
                nextQuery = default;
                commit = null;
            }
            if (closes[^1] <= 0 && timeProvider.GetUtcNow() >= nextQuery)
            {
                var rows = await sensexReads.ReadAsync("Sensex reference closes",
                    (input, ct) => PeerClosesAsync(input, peer, end, ct), token);
                if (rows.Length == 0) return Skip("Nifty reference index unavailable.");
                referenceId ??= rows[0].Instrument;
                if (rows[0].Instrument != referenceId) return Skip("Nifty reference instrument changed.");
                foreach (var row in rows)
                    if (row.Open is { } at && row.Price is { } value)
                        closes[(int)(at - open).TotalMinutes] = (double)value;
                nextQuery = timeProvider.GetUtcNow().AddMilliseconds(300);
            }
            if (closes[^1] <= 0 && closes[^2] > 0 &&
                decisionFeed?.For(peer).Reference(end) is { } reference)
            {
                closes[^1] = (double)reference.Close;
                streamReference = reference.Generation;
            }
            var waitingFor = recoveryEngine?.AwaitingKeyFor(r);
            var optionsWait = feed.MissingOptions(lastOpen, waitingFor);
            if (optionsWait != null && inputTiming.Waits == 0)
                feed.RequestBatch(end, null, waitingFor is { } keyToClose ? [keyToClose] : [], token);
            if (optionsWait != null && waitingFor is { } pending && inputTiming.Waits == 0)
                RequestClose(pending, null);
            var stockWait = leaders.MissingCloses(lastOpen);
            if (stockWait != null && history is { Enabled: true })
                _ = leaders.RecoverClosesAsync(end, history.ReadLeaderClosesAsync, token);
            if (stockWait != null) inputTiming.WaitingOnStocks = leaders.MissingSymbols(lastOpen);
            if (closes[^1] > 0) inputTiming.ReferenceMs ??= Offset();
            if (optionsWait == null) inputTiming.OptionsMs ??= Offset();
            if (stockWait == null) inputTiming.LeadersMs ??= Offset();
            var elapsed = timeProvider.GetUtcNow() - end;
            var expired = elapsed.TotalSeconds >= 4 || inputTiming.Waits >= 25;
            // Never occupy the serial worker for four seconds just for leaders.
            // Preserve the original grace period and the exact fallback rules
            // at its end. A normal wake retries the still-unclaimed minute.
            if (!expired && stockWait != null && elapsed.TotalSeconds >= 1 && canYield)
                return Skip("Waiting for final constituent closes; current minute remains eligible.");
            // Notifications are hints, never inputs. Recheck the actual snapshots
            // for subscription changes, invalidations and conflicting final bars.
            if (expired || optionsWait == null && stockWait == null && closes[^1] > 0)
            {
                panel = feed.Snapshot(open, r);
                stocks = leaders.Closes(open, r);
                inputTiming.SnapshotMs = Offset();
                if (expired || panel != null && panel.Prices.Values.Any(a => a[^1].Liquid) &&
                    (waitingFor == null || (panel.Prices.TryGetValue(waitingFor.Value, out var selected) && selected[^1].Volume > 0)) &&
                    stocks.Values.All(a => a[^1] > 0)) break;
            }
            inputTiming.Waits++;
            var delay = TimeSpan.FromMilliseconds(elapsed.TotalMilliseconds < 1000 ? 50 : 300);
            Task? signal = closes[^1] <= 0 ? commit : null;
            if (stockWait != null) signal = signal == null ? stockWait : Task.WhenAny(signal, stockWait);
            if (optionsWait != null) signal = signal == null ? optionsWait : Task.WhenAny(signal, optionsWait);
            if (signal != null)
            {
                try { await signal.WaitAsync(delay, timeProvider, token); }
                catch (TimeoutException) { /* Normal poll fallback; no additional SQL calls. */ }
            }
            else await Task.Delay(delay, timeProvider, token);
        } while (true);
        bool RouteChanged() => PaperDataSource.Of(gateway, "sensex") != source ||
            PaperDataSource.Of(gateway, "nifty") != peer ||
            streamGeneration is { } generation && decisionFeed?.For(source).CurrentSensex(generation) != true ||
            streamReference is { } version && decisionFeed?.For(peer).CurrentReference(version) != true;
        inputTiming.RouteChanged = RouteChanged();
        inputTiming.OptionRepairs = feed.Repairs(end);
        inputTiming.OptionBatch = feed.BatchReport(end);
        if (inputTiming.RouteChanged)
            return Skip("Index feed changed while collecting the closing minute.");
        if (closes[^1] <= 0)
            return Skip("The matching closed Nifty reference candle is unavailable.");
        if (stocks.Values.All(a => a[^1] <= 0)) return Skip("No closed constituent prices for this minute.");
        if (panel == null || !panel.Prices.Values.Any(a => a[^1].Liquid))
            return Skip("No verified Sensex option strip with a liquid closed minute.");

        var key = (day, panel.Expiry, source, peer, panel.Generation);
        if (retry != null)
        {
            if (retry.Cash != source || retry.Peer != peer || !retry.Ready(end, recoveryEngine) ||
                recoverySession != key || retry.Keys.Any(k => !panel.Prices.TryGetValue(k, out var p) ||
                    !p[^1].Valid || p[^1].Volume <= 0))
            {
                inputTiming.WaitingForInputs = false;
                return Skip("Discarded stale comparison retry.");
            }
            recoveryEngine = retry.Snapshot.CopyBeforeSignal();
        }
        // A change of cash or peer provider is not an option reconnect. Carry
        // only an already observed confirmation into the next closed minute.
        // BeginMinute enforces adjacency, expiry, strike, tick and option volume.
        if (recoverySession != key)
        {
            recoveryEngine = recoverySession is { } old && old.Day == day &&
                old.Expiry == panel.Expiry && old.Generation == panel.Generation
                ? recoveryEngine?.CopyConfirmation() : null;
            recoverySession = key;
            if (recoveryEngine == null) confirmedContract = null;
        }
        recoveryEngine ??= new(model, day);
        if (recoveryEngine.AwaitingKeyFor(r) is { } required &&
            (!panel.Prices.TryGetValue(required, out var barsForStrike) || barsForStrike.Length < r ||
             !barsForStrike[r-1].Valid || barsForStrike[r-1].Volume <= 0 ||
             !panel.Contracts.ContainsKey(required)))
            return Skip("Waiting for the confirmed option's closing minute.");
        inputTiming.WaitingForInputs = false;
        var chain = new SensexContinuationFeed.ObservedChain(panel);
        var data = new SessionData(day, panel.Expiry.DayNumber - day.DayNumber, cash, closes, stocks, chain);
        // Re-score an interrupted first rebound in isolation. The primary engine
        // retains its confirmed next-minute fallback until a position is opened.
        var evaluator = beforeSignal ?? recoveryEngine;
        var confirmation = evaluator.CopyConfirmation();
        var snapshot = evaluator.CopyBeforeSignal();
        var timing = inputTiming;
        EntryPlan? ScoreMinute()
        {
            var result = evaluator.BeginMinute(data, r, false, .05m);
            timing.ReadStrikes = chain.ReadStrikes;
            timing.UnavailableStrikes = chain.UnavailableStrikes;
            return result;
        }
        var plan = ScoreMinute();
        while (plan == null && beforeSignal == null && (evaluator.WaitingForStrike || chain.Missing.Count > 0))
        {
            var comparisonOnly = !evaluator.WaitingForStrike;
            if (comparisonOnly)
            {
                if (!feed.RequestComparisons(end, panel, chain.Missing, token)) break;
            }
            else
            {
                recoveryEngine = snapshot;
                inputTiming.WaitingForInputs = true;
                feed.RequestBatch(end, panel, chain.Missing, token);
                foreach (var strike in chain.Missing) RequestClose(strike, panel);
            }
            var read = feed.NextClosedPanelAsync(panel, open, r, chain.Missing, token, comparisonOnly);
            // The feed task only observes prices. As during a rebound watch,
            // serialize admissions, and keep the original panel deadline.
            // A nested chart retry performs its own full read and admission.
            // Do not let that serial work overrun a fast option response.
            // Long required waits still service the independent chart lane.
            if (joinPendingCharts != null && !comparisonOnly && !read.IsCompleted)
            {
                var grace = end.AddMilliseconds(720) - timeProvider.GetUtcNow();
                if (grace > TimeSpan.Zero)
                    await Task.WhenAny(read, Task.Delay(grace, timeProvider, token));
                if (!read.IsCompleted) await joinPendingCharts(read);
            }
            var next = await read;
            inputTiming.OptionRepairs = feed.Repairs(end);
            inputTiming.OptionBatch = feed.BatchReport(end);
            inputTiming.RouteChanged = RouteChanged();
            if (comparisonOnly && next == null && !inputTiming.RouteChanged) break;
            if (comparisonOnly)
            {
                recoveryEngine = snapshot;
                inputTiming.WaitingForInputs = true;
            }
            if (inputTiming.RouteChanged)
                return Skip("Index feed changed while waiting for a setup strike.");
            if (next == null) return Skip("Waiting for the setup strike's closed option minute.");
            stocks = leaders.Closes(open, r);
            if (stocks.Values.Any(a => a[^1] <= 0) || !next.Prices.Values.Any(a => a[^1].Liquid))
                return Skip("Closed inputs changed while waiting for a setup strike.");
            panel = next;
            inputTiming.StrikeRechecks++;
            inputTiming.SnapshotMs = Offset();
            inputTiming.WaitingForInputs = false;
            chain = new SensexContinuationFeed.ObservedChain(panel);
            data = new SessionData(day, panel.Expiry.DayNumber - day.DayNumber, cash, closes, stocks, chain);
            // Rescore the same minute from its untouched pre-signal state.
            evaluator = recoveryEngine = snapshot.CopyBeforeSignal();
            plan = ScoreMinute();
        }
        if (plan is null && canYield && confirmation == null && history is { Enabled: true } &&
            chain.HistoryShortfalls() is { Count: > 0 } shortfalls &&
            timeProvider.GetUtcNow() < end.AddMinutes(1))
        {
            inputTiming.HistoryShortfalls = shortfalls;
            // A cold contract can have its final close before its lookback.
            // Retain the pre-minute state; never revisit a real decision or
            // use a recovered history row as an opening print.
            recoveryEngine = snapshot;
            inputTiming.WaitingForInputs = true;
            return Skip("Waiting for prior Sensex option candles on the monitored strikes.");
        }
        if (plan is null && retry == null && canYield && confirmation == null && beforeSignal == null &&
            chain.Missing.Count != 0 && !evaluator.WaitingForStrike &&
            feed.DeferComparison(end, panel, chain.Missing, token))
        {
            comparisonRetry = new(end, feed, panel, [..chain.Missing], evaluator, snapshot, source, peer);
            return Skip("Incomplete option comparison; awaiting a verified close without repeating chart entries.");
        }
        if (plan is null) return Skip("No qualifying CE or PE option recovery setup on the closed data.");
        if (!panel.Contracts.TryGetValue(plan.Strike * plan.Setup.Side, out var binding) ||
            binding.Instrument.TickSize <= 0 ||
            InstrumentPriceIncrement.FromGrowwInstrumentMaster(binding.Instrument.TickSize) != plan.Tick)
            return Skip("Selected Sensex contract has no verified matching tick.");
        // Track preserves the binding instance only while that exact series stays subscribed.
        // A rolling strip can lose just this contract without changing the feed generation.
        if (plan.Stage != RecoveryStage.Signal && !ReferenceEquals(confirmedContract, binding))
        {
            recoveryEngine.Cancel();
            return Skip("Selected Sensex contract changed between signal and entry.");
        }
        if (beforeSignal == null) confirmedContract = null;
        var watch = new RecoveryWatch(feed, panel, binding, evaluator, plan)
            { IndexVersion = streamGeneration, PeerVersion = streamReference, Confirmation = confirmation };
        if (evaluator.FirstOpportunity(data) is { } first &&
            panel.Contracts.TryGetValue(first.Plan.Strike * plan.Setup.Side, out var earlyBinding) &&
            earlyBinding.Instrument.TickSize > 0 &&
            InstrumentPriceIncrement.FromGrowwInstrumentMaster(earlyBinding.Instrument.TickSize) == plan.Tick)
        {
            var early = watch with { Binding = earlyBinding, Engine = first.Engine, Plan = first.Plan,
                OriginalBinding = binding, OriginalPlan = plan, BeforeSignal = snapshot };
            watch = watch with { Early = early };
        }
        return (watch.Select(confidence), watch);
    }

    private bool RecoveryRouteChanged(RecoveryWatch? watch = null) => recoverySession is not { } session ||
        session.Source != PaperDataSource.Of(gateway, "sensex") ||
        session.Peer != PaperDataSource.Of(gateway, "nifty") ||
        watch?.IndexVersion is { } iv && decisionFeed?.For(session.Source).CurrentSensex(iv) != true ||
        watch?.PeerVersion is { } pv && decisionFeed?.For(session.Peer).CurrentReference(pv) != true;

    private async Task<bool> CanCommitRecoveryAsync(TradingDbContext db, RecoveryWatch watch,
        SensexContinuationFeed.Fill fill, int configuredLots, IServiceProvider services, CancellationToken token)
    {
        var lots = await services.GetRequiredService<ITradingLotConfigurationService>().GetAsync(token);
        var latest = await db.MarketPaperPositions.AsNoTracking().AnyAsync(p => p.Market == "sensex" &&
            p.ExecutionInstrumentId == watch.Contract.Id &&
            (p.Status == "Active" || p.OpenedAtUtc >= watch.Plan.Start || p.ClosedAtUtc >= watch.Plan.Start), token);
        if (await EfPaperKillSwitchService.ActiveAsync(db, token))
        {
            recoveryEngine?.Cancel();
            confirmedContract = null;
            return false;
        }
        var now = timeProvider.GetUtcNow();
        return !latest && lots.SensexLots == configuredLots && !degradedManagement.ContainsKey("sensex") &&
            recoverySession is { } session && session.Source == PaperDataSource.Of(gateway, "sensex") &&
            session.Peer == PaperDataSource.Of(gateway, "nifty") &&
            (watch.IndexVersion is not { } iv || decisionFeed?.For(session.Source).CurrentSensex(iv) == true) &&
            (watch.PeerVersion is not { } pv || decisionFeed?.For(session.Peer).CurrentReference(pv) == true) &&
            IndexEntryWindowPolicy.AllowsEntry(TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, IndiaTimeZone).DateTime),
                TimeOnly.ParseExact(options.Value.EntryWindowStart, "HH:mm"),
                TimeOnly.ParseExact(options.Value.EntryCutoff, "HH:mm")) &&
            watch.Feed.Current(watch.Panel, watch.Binding, watch.Plan, fill, now);
    }
}
