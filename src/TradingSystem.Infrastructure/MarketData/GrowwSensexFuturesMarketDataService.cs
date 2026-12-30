using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

/// <summary>
/// Independent closed-minute history for each index, plus Sensex quotes.
/// Sensex index history must be usable independently of optional futures context.
/// Cash volume is never substituted for futures participation.
/// </summary>
internal sealed partial class GrowwSensexFuturesMarketDataService(
    IServiceScopeFactory scopeFactory,
    IGrowwReadOnlyGateway gateway,
    GrowwQuoteNormalizer normalizer,
    IOptions<LiveNiftyOptions> options,
    TimeProvider timeProvider,
    ILogger<GrowwSensexFuturesMarketDataService> logger, NativeMinuteTimings timings,
    SensexMinuteCache? minutes = null, NiftyDecisionFeed? nifty = null,
    TradingEngineEvidenceRecorder? recorder = null, SensexContinuationFeed? optionFeed = null,
    UpstoxPaperDataClient? minuteReader = null) : BackgroundService
{
    private static readonly TimeZoneInfo IndiaTimeZone = FindIndiaTimeZone();
    private readonly SensexVolumeReview volumeReview = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        await Task.WhenAll(RunQuotesAsync(stoppingToken),
            RunCloseClockAsync(stoppingToken),
            RunFutureProofAsync(stoppingToken),
            RunStandbyFutureAsync(stoppingToken),
            RunMinutesAsync(TradingMarketCatalog.Nifty, stoppingToken),
            RunMinutesAsync(TradingMarketCatalog.Sensex, stoppingToken));
    }

    // On startup, join the current publication window if it is still open.
    // Subsequent iterations must advance even if the first pass finished early.
    internal static DateTimeOffset NextBoundary(DateTimeOffset now, DateTimeOffset previous, int cutoffMs)
    {
        var current = NiftyClosedMinuteRefresh.CloseAt(now);
        if (current <= previous) return previous.AddMinutes(1);
        return now < current.AddMilliseconds(cutoffMs) ? current : current.AddMinutes(1);
    }

    private async Task RunFutureProofAsync(CancellationToken token)
    {
        if (nifty == null || minuteReader == null) return;
        DateTimeOffset end = default;
        while (!token.IsCancellationRequested)
        {
            var now = timeProvider.GetUtcNow();
            end = NextBoundary(now, end, 1000);
            if (end.AddMilliseconds(115) > now)
                await Task.Delay(end.AddMilliseconds(115) - now, timeProvider, token);
            if (!minuteReader.Enabled ||
                !MinuteDue(TradingMarketCatalog.Nifty, TimeZoneInfo.ConvertTime(end, IndiaTimeZone), out var closing)
                || closing) continue;
            // The first check can find a complete stream, then lose its
            // volume proof or binding during a handoff. Recheck eligibility,
            // not the network: proofEnd permits only one read per minute.
            foreach (var ms in new[] { 115, 325, 525, 700 })
            {
                var wait = end.AddMilliseconds(ms) - timeProvider.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, timeProvider, token);
                if (timeProvider.GetUtcNow() >= end.AddSeconds(1)) break;
                await nifty.RecoverFutureAsync(end, minuteReader.ReadFutureProofAsync, token);
                nifty.WakeStandby(end);
            }
        }
    }

    // The 15-second route warmer is too late for a sub-second handoff.
    // One scoped read only on a missing pair, outside the timer and selected provider.
    private async Task RunStandbyFutureAsync(CancellationToken token)
    {
        if (nifty == null || gateway is not PaperMarketDataGateway paper) return;
        DateTimeOffset end = default;
        while (!token.IsCancellationRequested)
        {
            var now = timeProvider.GetUtcNow();
            end = NextBoundary(now, end, 1000);
            // A correction to cumulative volume can invalidate an apparently
            // complete pair AFTER the first check. Only the checks repeat,
            // never the broker request. Keep its deadline inside this second.
            var request = await FirstStandbyRequestAsync(end, timeProvider, nifty.StandbyFutureRequest, token);
            var remaining = end.AddSeconds(1) - timeProvider.GetUtcNow();
            if (request == null || remaining <= TimeSpan.Zero) continue;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(remaining < TimeSpan.FromMilliseconds(750) ? remaining : TimeSpan.FromMilliseconds(750));
                var history = await paper.ReadNativeHistoryAsync("Groww",
                    new("NSE", "FNO", request.Symbol, end.AddMinutes(-1), end, "1minute"), timeout.Token);
                if (!timeout.IsCancellationRequested && timeProvider.GetUtcNow() < end.AddSeconds(1) &&
                    nifty.For("Groww").SupplyFuture(request, history))
                    nifty.WakeStandby(end);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { StandbyFailed(logger, error.GetType().Name); }
        }
    }

    internal static async Task<NiftyDecisionFeed.GrowwRequest?> FirstStandbyRequestAsync(
        DateTimeOffset end, TimeProvider clock, Func<DateTimeOffset,NiftyDecisionFeed.GrowwRequest?> missing,
        CancellationToken token)
    {
        foreach (var ms in new[] { 125, 375, 600 })
        {
            var wait = end.AddMilliseconds(ms) - clock.GetUtcNow();
            if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, token);
            token.ThrowIfCancellationRequested();
            if (clock.GetUtcNow() >= end.AddSeconds(1)) break;
            if (missing(end) is { } request) return request;
        }
        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Groww standby future unavailable ({FailureType}).")]
    private static partial void StandbyFailed(ILogger logger, string failureType);

    private async Task RunQuotesAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = timeProvider.GetUtcNow();
                if (IsMarketWindow(now))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(FuturesFeedPollingCycle.QuoteTimeout);
                    await FuturesFeedPollingCycle.RunAsync(market => ProcessAsync(market, now, timeout.Token), exception => LogPollingFailed(logger, exception), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { LogPollingFailed(logger, exception); }
            await Task.Delay(TimeSpan.FromSeconds(options.Value.PollIntervalSeconds), stoppingToken);
        }
    }

    private async Task ProcessAsync(TradingMarketDefinition market, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var india = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        var today = DateOnly.FromDateTime(india.Date);
        var future = await db.Instruments.Where(value => value.Exchange == market.Exchange &&
                value.Type == InstrumentType.Future &&
                value.TradingSymbol.StartsWith(market.ExecutionUnderlying) &&
                value.ExpiryDate >= today && value.IsActive)
            .OrderBy(value => value.ExpiryDate).ThenBy(value => value.TradingSymbol)
            .FirstOrDefaultAsync(cancellationToken);
        if (future?.GrowwSymbol is null) return;

        var quote = market == TradingMarketCatalog.Sensex && gateway is PaperMarketDataGateway paper
            ? await paper.ReadSensexSupplementAsync(future.TradingSymbol, cancellationToken)
            : await gateway.GetQuoteAsync(new(market.Exchange, "FNO", future.TradingSymbol), cancellationToken);
        var received = timeProvider.GetUtcNow();
        var observation = normalizer.Normalize(future.Id, quote, received);
        await scope.ServiceProvider.GetRequiredService<MarketDataProcessor>()
            .ProcessAsync(observation, cancellationToken, aggregateCandles: false);
    }

    // No network, DB query or busy wait on the boundary. Snapshot independently
    // from both history loops, even if a provider is still serving the last request.
    private async Task RunCloseClockAsync(CancellationToken token)
    {
        if (nifty == null) return;
        DateTimeOffset close = default;
        while (!token.IsCancellationRequested)
        {
            var now = timeProvider.GetUtcNow();
            close = NextBoundary(now, close, 3250);
            if (close.AddMilliseconds(50) > now)
                await Task.Delay(close.AddMilliseconds(50) - now, timeProvider, token);
            if (!MinuteDue(TradingMarketCatalog.Sensex, TimeZoneInfo.ConvertTime(close, IndiaTimeZone), out _)) continue;
            nifty.Pulse();
            nifty.For("Groww").Pulse();
            optionFeed?.Prime(close, token);
            optionFeed?.CheckQuietStrikes(close, token);
            var standby = ReadSensexStandbyAsync(close, token);
            // A proof started at 650 ms leaves only 70 ms of the comparison
            // window for three reads. Try as soon as the 210 ms spacing
            // allows, without waking the routing lane more often.
            foreach (var ms in new[] { 210, 300, 450, 530, 605, 650, 825 })
            {
                var wait = close.AddMilliseconds(ms) - timeProvider.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, timeProvider, token);
                if (ms is not (530 or 605)) nifty.WakeStandby(close);
                optionFeed?.CheckQuietStrikes(close, token, retry: true);
            }
            var until = close.AddSeconds(1) - timeProvider.GetUtcNow();
            if (until > TimeSpan.Zero) await Task.Delay(until, timeProvider, token);
            if (recorder != null)
                await recorder.RecordAsync("nifty", "latency", "IndexDelivery", "MinuteBoundary",
                    $"Nifty and Sensex inputs at {close:O}.", timeProvider.GetUtcNow(),
                    nifty.DeliverySnapshot(close, timings), token);
            // A late verified close can still save this minute. The entry lane
            // rechecks ownership, position state, readiness and the exact bar.
            foreach (var ms in new[] { 1050, 1500, 2250, 3250 })
            {
                var wait = close.AddMilliseconds(ms) - timeProvider.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, timeProvider, token);
                nifty.WakeStandby(close);
            }
            var standbyResult = await standby;
            // The one-second snapshot can precede both the history response
            // and a feed change. Record the final recovery evidence only for
            // an outstanding or late publication on this separate clock.
            if (recorder != null)
            {
                var wait = close + SensexMinuteCache.Deadline - timeProvider.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, timeProvider, token);
                var source = PaperDataSource.Of(gateway, "sensex");
                var history = timings.Read("sensex", source, close);
                var latest = history?.Retry ?? history?.First;
                var future = minutes?.TrackedFuture(close);
                var previousMinute = volumeReview.Roll(close, future != null && latest?.CurrentFuture != true &&
                    standbyResult?.Outcome != "Stored" ? new(future.Id, future.TradingSymbol, close) : null);
                if (previousMinute != null || latest?.CurrentFuture != true || latest.FutureSavedMs >= 1000 ||
                    history?.OtherProvider != null || standbyResult != null)
                    await recorder.RecordAsync("sensex", "latency", "SensexVolume", "PublicationCheck",
                        $"Sensex volume delivery at {close:O}.", timeProvider.GetUtcNow(),
                        new { close, source, contract = future?.TradingSymbol, previousMinute,
                            history, standbyResult, alternate = timings.Read("sensex",
                            source == "Groww" ? "Upstox" : "Groww", close) }, token);
            }
        }
    }

    // Neither a slow quote request nor another index should consume the 12s decision window.
    // The timer only checks the in-memory gate; no per-second database or broker polling.
    private async Task RunMinutesAsync(TradingMarketDefinition market, CancellationToken token)
    {
        var fast = nifty != null;
        var gate = new NiftyClosedMinuteRefresh(retrySeconds: 4, firstAttemptMs: fast ? 50 : 1000);
        var bootstrapped = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        Task<CloseContracts?>? contracts = null;
        DateTimeOffset prepared = default;
        // The shorter tick inspects memory only. Only verified publication
        // misses can consume additional attempts, never HTTP failures.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(fast ? 100 : 1000), timeProvider);
        while (await timer.WaitForNextTickAsync(token))
        {
            var now = timeProvider.GetUtcNow();
            var india = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
            if (fast && india.Second == 59)
            {
                var next = NiftyClosedMinuteRefresh.CloseAt(now).AddMinutes(1);
                if (next > prepared && contracts is not { IsCompleted: false } &&
                    MinuteDue(market, TimeZoneInfo.ConvertTime(next, IndiaTimeZone), out _))
                {
                    prepared = next;
                    contracts = PrepareContractsAsync(market, next, token);
                }
            }
            if (!MinuteDue(market, india, out var closingBar)) continue;
            var start = new DateTimeOffset(india.Date + market.SessionStart.ToTimeSpan(), india.Offset).ToUniversalTime();
            var provider = PaperDataSource.Of(gateway, market.Code);
            var first = fast && provider is ("Upstox" or "Groww") &&
                NiftyClosedMinuteRefresh.EarlyRepair(NiftyClosedMinuteRefresh.CloseAt(now), now)
                ? timings.Read(market.Code, provider, NiftyClosedMinuteRefresh.CloseAt(now))?.First : null;
            var missing = first is { Failure: null, ProviderMismatch: false } &&
                (first.CurrentSpot == false || first.CurrentFuture == false);
            var futureOnly = false;
            var repairSensexPair = false;
            if (!gate.Begin(now, provider, missing))
            {
                var end = NiftyClosedMinuteRefresh.CloseAt(now);
                if (market == TradingMarketCatalog.Sensex && fast && !closingBar &&
                    NiftyClosedMinuteRefresh.SensexRepairWindow((now - end).TotalMilliseconds))
                {
                    var trace = timings.Read(market.Code, provider, end);
                    futureOnly = gate.RepairSensexFuture(now, provider, trace);
                    if (!futureOnly)
                        repairSensexPair = gate.RepairSensexFuture(now, provider, trace, includeMissingCash: true);
                }
                if (!futureOnly && !repairSensexPair && (market != TradingMarketCatalog.Nifty || nifty == null || provider != "Upstox" ||
                    closingBar || !NiftyClosedMinuteRefresh.PairRepairWindow((now - end).TotalMilliseconds) ||
                    nifty.PairDelivered(end, now) ||
                    !gate.RepairPair(now, timings.Read(market.Code, provider, end)))) continue;
            }
            var day = DateOnly.FromDateTime(india.Date);
            var bootstrap = market == TradingMarketCatalog.Nifty && bootstrapped.GetValueOrDefault(provider) != day;
            var needIndex = !futureOnly && (bootstrap || closingBar || provider == "Upstox" || repairSensexPair);
            timings.Begin(market.Code, provider, now, needIndex, futureOnly);
            var stage = "InstrumentLookup";
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Allow the gateway's 5s primary timeout to fall through to the verified backup.
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var pair = CloseContracts.Ready(contracts, market, now);
                var future = pair?.Future ?? await db.Instruments.AsNoTracking().Where(i => i.Exchange == market.Exchange &&
                    i.Type == InstrumentType.Future && i.TradingSymbol.StartsWith(market.ExecutionUnderlying) &&
                    i.ExpiryDate >= day && i.IsActive).OrderBy(i => i.ExpiryDate).ThenBy(i => i.TradingSymbol)
                    .FirstOrDefaultAsync(timeout.Token);
                if (market == TradingMarketCatalog.Sensex) minutes?.Track(future);
                if (market == TradingMarketCatalog.Nifty) nifty?.Track(future);
                if (future?.GrowwSymbol is null && market != TradingMarketCatalog.Sensex)
                {
                    timings.Failed(market.Code, provider, now, "MissingFuturesInstrument");
                    continue;
                }
                var index = needIndex ? pair?.Cash ?? await db.Instruments.AsNoTracking().SingleOrDefaultAsync(i =>
                    i.Exchange == market.Exchange && i.Type == InstrumentType.Index && i.IsActive &&
                    i.TradingSymbol == market.UnderlyingSymbol, timeout.Token) : null;
                if (needIndex && index?.GrowwSymbol is null)
                {
                    timings.Failed(market.Code, provider, now, "MissingIndexInstrument");
                    continue;
                }
                stage = "HistoryImport";
                if (await RefreshPairAsync(db, market, future, index, provider, start, now,
                    scope.ServiceProvider.GetRequiredService<GrowwHistoricalCandleImporter>(), timeout.Token, bootstrap,
                    futureOnly, repairSensexPair, pair?.Cash)
                    && PaperDataSource.Of(gateway, market.Code) == provider)
                {
                    gate.Confirm();
                    if (market == TradingMarketCatalog.Nifty) nifty?.Stored(provider, NiftyClosedMinuteRefresh.CloseAt(now));
                    if (bootstrap) bootstrapped[provider] = day;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                timings.Failed(market.Code, provider, now, stage + FailureType(error));
                LogPollingFailed(logger, error);
            }
        }
    }

    private static string FailureType(Exception error) =>
        error is OperationCanceledException or TimeoutException ? "Timeout" : "Failed";

    internal static async Task<DateTimeOffset> FirstMissingCashAsync(TradingDbContext db, Guid instrument,
        string provider, DateTimeOffset open, CancellationToken token)
    {
        // A new process is not a new trading day. Only skip a verified prefix
        // of full regular sessions for this exact instrument and native source.
        // A holiday or uncertain coverage falls back to the normal history API.
        var from = open.AddDays(-7);
        var saved = await db.Candles.AsNoTracking().RegularEntryHours().Where(c =>
            c.InstrumentId == instrument && c.IntervalSeconds == 60 && c.Source == provider &&
            c.OpenTimeUtc >= from && c.OpenTimeUtc < open && c.Low > 0 &&
            c.Open >= c.Low && c.Close >= c.Low && c.Open <= c.High && c.Close <= c.High)
            .Select(c => c.OpenTimeUtc).ToArrayAsync(token);
        var stamps = saved.ToHashSet();
        for (var day = from; day < open; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            for (var i = 0; i < 375; i++)
                if (!stamps.Contains(day.AddMinutes(i))) return day;
        }
        return open;
    }

    private async Task<bool> RefreshPairAsync(TradingDbContext db, TradingMarketDefinition market,
        Instrument? future, Instrument? index,
        string provider, DateTimeOffset start, DateTimeOffset now, GrowwHistoricalCandleImporter importer,
        CancellationToken token, bool bootstrap = false, bool futureOnly = false, bool repairSensexPair = false,
        Instrument? preparedCash = null)
    {
        timings.Requested(market.Code, provider, now);
        var expected = NiftyClosedMinuteRefresh.CloseAt(now).AddMinutes(-1);
        var boundary = expected.AddMinutes(1);
        // On restart the first socket bar is incomplete. Share one bounded
        // same-route read across missing legs, never across brokers or retries.
        var proof = new Lazy<Task<UpstoxPaperDataClient.BoundaryPair?>>(ReadProofAsync);
        async Task<UpstoxPaperDataClient.BoundaryPair?> ReadProofAsync()
        {
            if (minuteReader is not { Enabled: true } || index == null || futureOnly || repairSensexPair ||
                PaperDataSource.Of(gateway, market.Code) != provider ||
                timings.Read(market.Code, provider, boundary) is not { Retry: null } ||
                timeProvider.GetUtcNow() >= boundary.AddMilliseconds(760) ||
                nifty?.For(provider).HasStreamClose(market == TradingMarketCatalog.Sensex, boundary,
                    timeProvider.GetUtcNow()) == true) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(175));
            try
            {
                var answer = await minuteReader.ReadBoundaryPairAsync(index, future, boundary, deadline.Token)
                    .WaitAsync(deadline.Token);
                return deadline.IsCancellationRequested ? null : answer;
            }
            catch (Exception error) when (!token.IsCancellationRequested && Execution.NiftyOptionWindow.Recoverable(error))
            {
                return null;
            }
        }
        async Task<GrowwHistoricalCandles> Fetch(string segment, string symbol, bool repair = false)
        {
            GrowwHistoricalCandles result;
            try
            {
                var from = repair || repairSensexPair ? expected : start;
                if (!repair && bootstrap && segment == "CASH" && index != null)
                {
                    // The future is already publishing on the original scope.
                    await using var prior = scopeFactory.CreateAsyncScope();
                    from = await FirstMissingCashAsync(prior.ServiceProvider.GetRequiredService<TradingDbContext>(),
                        index.Id, provider, start, token);
                }
                var request = new GrowwHistoricalCandleRequest(market.Exchange, segment, symbol, from, now, "1minute");
                // A supplemental Sensex future must not flip the cash/option provider.
                var pinned = market == TradingMarketCatalog.Sensex ? segment == "FNO" : repair;
                result = gateway is not PaperMarketDataGateway paper
                    ? await gateway.GetHistoricalCandlesAsync(request, token)
                    : futureOnly || repairSensexPair ? await paper.ReadFreshNativeHistoryAsync(provider, request, token)
                    : pinned ? await paper.ReadNativeHistoryAsync(provider, request, token,
                        scheduledClose: market == TradingMarketCatalog.Sensex && segment == "FNO")
                    : await paper.ReadHistoryAsync(request, scheduledClose: true, token);
            }
            catch (Exception error)
            {
                timings.Failed(market.Code, provider, now,
                    (segment == "CASH" ? "IndexHistory" : "FuturesHistory") + FailureType(error));
                throw;
            }
            if (result.IntervalInMinutes != 1)
                timings.Failed(market.Code, provider, now, "UnexpectedHistoryInterval");
            timings.Record(market.Code, provider, now, segment == "CASH", saved: false,
                mismatch: result.Source != provider);
            if (!repair && provider == "Upstox" && result.Source == provider && result.IntervalInMinutes == 1 &&
                (segment == "CASH" || market == TradingMarketCatalog.Nifty) && !Current(result))
            {
                var pair = await proof.Value;
                var bar = segment == "CASH" ? pair?.Cash : pair?.Future;
                if (bar != null && PaperDataSource.Of(gateway, market.Code) == provider &&
                    timeProvider.GetUtcNow() < boundary.AddMilliseconds(950))
                    return result with { Candles = [..result.Candles, bar], ClosingPrice = bar.Close };
            }
            return result;
        }
        bool Current(GrowwHistoricalCandles bars) => bars.Candles.Any(x =>
            GrowwHistoricalCandleImporter.ParseIndiaTimestamp(x.SourceTimestamp) == expected);
        if (market == TradingMarketCatalog.Sensex)
        {
            // Start both native reads together; publish each leg independently.
            // A futures timeout never holds up cash and neither task shares an EF context.
            async Task<bool> SensexCashAsync()
            {
                var repair = index is null;
                // The futures task can finish while this lookup is suspended.
                // Mark cash outstanding before the first await, not after the
                // lookup: otherwise the pair transiently reports ready.
                if (repair) timings.RequestSpot(market.Code, provider, now);
                index ??= preparedCash ?? await db.Instruments.AsNoTracking().SingleOrDefaultAsync(i =>
                    i.Exchange == market.Exchange && i.Type == InstrumentType.Index && i.IsActive &&
                    i.TradingSymbol == market.UnderlyingSymbol, token);
                if (index?.GrowwSymbol is null)
                {
                    timings.Failed(market.Code, provider, now, "MissingIndexInstrument");
                    return false;
                }
                var complete = true;
                if (!repair || !await db.Candles.AnyAsync(c => c.InstrumentId == index.Id &&
                    c.IntervalSeconds == 60 && c.Source == provider && c.OpenTimeUtc == expected, token))
                {
                    var cash = await Fetch("CASH", index.GrowwSymbol, repair);
                    if (cash.Source != provider || cash.IntervalInMinutes != 1 ||
                        PaperDataSource.Of(gateway, market.Code) != provider) return false;
                    await importer.ImportAsync(index, cash, now, token,
                        repair ? expected : null, repair ? expected.AddMinutes(1) : null);
                    complete = Current(cash);
                    timings.Record(market.Code, provider, now, spot: true, saved: true, current: complete);
                }
                else timings.VerifiedStoredSpot(market.Code, provider, now);
                if (complete) nifty?.SensexStored(provider, expected.AddMinutes(1));
                return complete;
            }
            async Task<bool> SensexFutureAsync()
            {
                if (future?.GrowwSymbol is null)
                {
                    timings.Failed(market.Code, provider, now, "MissingFuturesInstrument");
                    return false;
                }
                var supplement = await Fetch("FNO", future.GrowwSymbol, repair: futureOnly);
                if (supplement.Source != provider || supplement.IntervalInMinutes != 1) return false;
                volumeReview.Observe(future.Id, provider, expected.AddMinutes(1), supplement);
                var published = Current(supplement);
                supplement = NiftyClosedMinuteRefresh.PublishedFutures(supplement);
                var positive = Current(supplement);
                if (provider == "Upstox" && minutes != null && !positive)
                    supplement = minutes.SupplyMissingFuture(future.TradingSymbol, expected, supplement);
                // One bounded alternate endpoint on the first confirmed history
                // miss. Preserve the original history if the quote is unusable.
                var publication = positive ? "History" : Current(supplement) ? "Stream" :
                    published ? "NoPositiveVolume" : "BarAbsent";
                var end = expected.AddMinutes(1);
                if (provider == "Upstox" && minuteReader != null && !Current(supplement) &&
                    timings.Read(market.Code, provider, end) is { Retry: null } &&
                    timeProvider.GetUtcNow() < end.AddMilliseconds(750))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(175));
                    try
                    {
                        if (await minuteReader.ReadSensexFutureCloseAsync(future, end, deadline.Token) is { } bar)
                        {
                            supplement = supplement with { Candles = [.. supplement.Candles, bar] };
                            publication = "ClosedQuote";
                        }
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && Execution.NiftyOptionWindow.Recoverable(error))
                    {
                        publication += ":QuoteUnavailable";
                    }
                }
                await using var futureScope = scopeFactory.CreateAsyncScope();
                await futureScope.ServiceProvider.GetRequiredService<GrowwHistoricalCandleImporter>()
                    .ImportAsync(future, supplement, now, token);
                var fresh = Current(supplement);
                timings.Record(market.Code, provider, now, spot: false, saved: true, current: fresh,
                    publication: publication);
                if (fresh) nifty?.SensexFutureStored(provider, future.Id, expected.AddMinutes(1));
                return fresh;
            }
            if (futureOnly) return await SensexFutureAsync();
            var saved = await Task.WhenAll(SensexCashAsync(), SensexFutureAsync());
            return saved[0] && saved[1];
        }
        if (future?.GrowwSymbol is null) return false;
        async Task<bool> PublishCashAsync(Instrument cash)
        {
            var result = await Fetch("CASH", cash.GrowwSymbol!);
            if (result.Source != provider || result.IntervalInMinutes != 1) return false;
            await using var cashScope = scopeFactory.CreateAsyncScope();
            await cashScope.ServiceProvider.GetRequiredService<GrowwHistoricalCandleImporter>()
                .ImportAsync(cash, result, now, token);
            var present = Current(result);
            timings.Record(market.Code, provider, now, spot: true, saved: true, current: present);
            if (present) nifty?.CashCommitted(provider, expected.AddMinutes(1));
            return present;
        }
        var missingFuture = provider == "Groww" ? nifty?.For("Groww").MissingFuture(expected.AddMinutes(1)) : null;
        async Task<bool> PublishFutureAsync()
        {
            var history = await Fetch("FNO", future.GrowwSymbol);
            if (history.Source != provider || history.IntervalInMinutes != 1) return false;
            history = NiftyClosedMinuteRefresh.PublishedFutures(history);
            await importer.ImportAsync(future, history, now, token);
            var active = Current(history);
            if (active) nifty?.For(provider).NoteCommit(expected.AddMinutes(1), future.Id);
            if (active && provider == "Groww")
            {
                if (missingFuture != null && missingFuture.Id == future.Id && missingFuture.Symbol == future.GrowwSymbol)
                    nifty?.For("Groww").SupplyFuture(missingFuture, history);
                nifty?.GrowwClosed(false, expected.AddMinutes(1));
            }
            if (index != null || !active)
                timings.Record(market.Code, provider, now, spot: false, saved: true, current: active);
            return active;
        }
        // Each leg commits independently, on its own context. Neither a slow
        // cash response nor a futures fault can hold up the other notification.
        if (index != null)
        {
            var pair = await Task.WhenAll(PublishFutureAsync(), PublishCashAsync(index));
            return pair[0] && pair[1];
        }
        var active = await PublishFutureAsync();
        GrowwHistoricalCandles indexHistory;
        {
            // Groww normally closes cash bars on the next quote. Never declare the
            // pair ready on futures alone when that quote is delayed or absent.
            if (!active || PaperDataSource.Of(gateway, market.Code) != provider) return false;
            var cash = await db.Instruments.AsNoTracking().Where(i => i.Exchange == market.Exchange &&
                    i.Type == InstrumentType.Index && i.IsActive && i.TradingSymbol == market.UnderlyingSymbol)
                .Select(i => new
                {
                    Instrument = i,
                    Stored = db.Candles.Any(c => c.InstrumentId == i.Id && c.IntervalSeconds == 60 &&
                        c.Source == provider && c.OpenTimeUtc == expected)
                }).SingleOrDefaultAsync(token);
            // Publish readiness only after the cash lookup. If a repair is needed,
            // mark it outstanding before publishing the futures completion.
            if (cash?.Stored != true) timings.RequestSpot(market.Code, provider, now);
            timings.Record(market.Code, provider, now, spot: false, saved: true, current: true);
            if (cash?.Stored == true) return true;
            index = cash?.Instrument;
            if (index?.GrowwSymbol == null)
            {
                timings.Failed(market.Code,provider,now,"MissingIndexInstrument");
                return false;
            }
            indexHistory = await Fetch("CASH", index.GrowwSymbol, repair: true);
            if (indexHistory.Source != provider || indexHistory.IntervalInMinutes != 1 ||
                PaperDataSource.Of(gateway,market.Code) != provider) return false;
        }
        await importer.ImportAsync(index!, indexHistory, now, token, expected, expected.AddMinutes(1));
        var currentSpot = Current(indexHistory);
        if (currentSpot) nifty?.CashCommitted(provider, expected.AddMinutes(1));
        timings.Record(market.Code, provider, now, spot: true, saved: true, current: currentSpot);
        return active && currentSpot;
    }

    // Read the last completed minute even though regular quote polling has ended.
    // This does not change session times or authorize ticks/orders after close.
    internal static bool MinuteDue(TradingMarketDefinition market, DateTimeOffset india, out bool closingBar)
    {
        var time = india.TimeOfDay;
        var end = market.SessionEnd.ToTimeSpan();
        closingBar = time >= end && time < end.Add(TimeSpan.FromMinutes(1));
        return india.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            time >= market.SessionStart.ToTimeSpan().Add(TimeSpan.FromMinutes(1)) && (time < end || closingBar);
    }

    private static bool IsMarketWindow(DateTimeOffset now)
    {
        var india = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        if (india.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var time = TimeOnly.FromDateTime(india.DateTime);
        return time >= new TimeOnly(9, 15) && time <= new TimeOnly(15, 30);
    }

    private static TimeZoneInfo FindIndiaTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch (TimeZoneNotFoundException)
        { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Index futures confirmation polling failed.")]
    private static partial void LogPollingFailed(ILogger logger, Exception exception);
}
