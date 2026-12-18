using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

/// <summary>
/// Independent closed-minute history for each index, plus Sensex quotes.
/// The cash index itself has no useful traded volume, so substituting its zero volume makes
/// every Sensex volume rule and VWAP audit misleading.
/// </summary>
internal sealed partial class GrowwSensexFuturesMarketDataService(
    IServiceScopeFactory scopeFactory,
    IGrowwReadOnlyGateway gateway,
    GrowwQuoteNormalizer normalizer,
    IOptions<LiveNiftyOptions> options,
    TimeProvider timeProvider,
    ILogger<GrowwSensexFuturesMarketDataService> logger, NativeMinuteTimings timings,
    WorkspaceFuturesPressureCache? pressure = null) : BackgroundService
{
    private static readonly TimeZoneInfo IndiaTimeZone = FindIndiaTimeZone();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        await Task.WhenAll(RunQuotesAsync(stoppingToken),
            RunMinutesAsync(TradingMarketCatalog.Nifty, stoppingToken),
            RunMinutesAsync(TradingMarketCatalog.Sensex, stoppingToken));
    }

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

        var quote = await gateway.GetQuoteAsync(new(market.Exchange, "FNO", future.TradingSymbol),
            cancellationToken);
        var received = timeProvider.GetUtcNow();
        var observation = normalizer.Normalize(future.Id, quote, received);
        var result = await scope.ServiceProvider.GetRequiredService<MarketDataProcessor>()
            .ProcessAsync(observation, cancellationToken, aggregateCandles: false);
        if (result.Validation.Accepted && market.Code == "sensex")
            pressure?.ObserveReceipt("sensex",future.TradingSymbol,future.LotSize,quote,received);
    }

    // Neither a slow quote request nor another index should consume the 12s decision window.
    // The timer only checks the in-memory gate; no per-second database or broker polling.
    private async Task RunMinutesAsync(TradingMarketDefinition market, CancellationToken token)
    {
        var gate = new NiftyClosedMinuteRefresh(retrySeconds: 4);
        var bootstrapped = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), timeProvider);
        while (await timer.WaitForNextTickAsync(token))
        {
            var now = timeProvider.GetUtcNow();
            var india = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
            if (!MinuteDue(market, india, out var closingBar)) continue;
            var start = new DateTimeOffset(india.Date + market.SessionStart.ToTimeSpan(), india.Offset).ToUniversalTime();
            var provider = PaperDataSource.Of(gateway, market.Code);
            if (!gate.Begin(now, provider)) continue;
            var day = DateOnly.FromDateTime(india.Date);
            var bootstrap = market == TradingMarketCatalog.Nifty && bootstrapped.GetValueOrDefault(provider) != day;
            var needIndex = bootstrap || closingBar || provider == "Upstox";
            timings.Begin(market.Code, provider, now, needIndex);
            var stage = "InstrumentLookup";
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Allow the gateway's 5s primary timeout to fall through to the verified backup.
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var future = await db.Instruments.AsNoTracking().Where(i => i.Exchange == market.Exchange &&
                    i.Type == InstrumentType.Future && i.TradingSymbol.StartsWith(market.ExecutionUnderlying) &&
                    i.ExpiryDate >= day && i.IsActive).OrderBy(i => i.ExpiryDate).ThenBy(i => i.TradingSymbol)
                    .FirstOrDefaultAsync(timeout.Token);
                if (future?.GrowwSymbol is null)
                {
                    timings.Failed(market.Code, provider, now, "MissingFuturesInstrument");
                    continue;
                }
                var index = needIndex ? await db.Instruments.AsNoTracking().SingleOrDefaultAsync(i =>
                    i.Exchange == market.Exchange && i.Type == InstrumentType.Index && i.IsActive &&
                    i.TradingSymbol == market.UnderlyingSymbol, timeout.Token) : null;
                if (needIndex && index?.GrowwSymbol is null)
                {
                    timings.Failed(market.Code, provider, now, "MissingIndexInstrument");
                    continue;
                }
                stage = "HistoryImport";
                if (await RefreshPairAsync(db, market, future, index, provider, start, now,
                    scope.ServiceProvider.GetRequiredService<GrowwHistoricalCandleImporter>(), timeout.Token, bootstrap)
                    && PaperDataSource.Of(gateway, market.Code) == provider)
                {
                    gate.Confirm();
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

    private async Task<bool> RefreshPairAsync(TradingDbContext db, TradingMarketDefinition market,
        Instrument future, Instrument? index,
        string provider, DateTimeOffset start, DateTimeOffset now, GrowwHistoricalCandleImporter importer,
        CancellationToken token, bool bootstrap = false)
    {
        timings.Requested(market.Code, provider, now);
        var expected = NiftyClosedMinuteRefresh.CloseAt(now).AddMinutes(-1);
        async Task<GrowwHistoricalCandles> Fetch(string segment, string symbol, bool repair = false)
        {
            GrowwHistoricalCandles result;
            try
            {
                var from = repair ? expected : bootstrap && segment == "CASH" ? start.AddDays(-7) : start;
                var request = new GrowwHistoricalCandleRequest(market.Exchange, segment, symbol, from, now, "1minute");
                result = repair && gateway is PaperMarketDataGateway paper
                    ? await paper.ReadNativeHistoryAsync(provider, request, token)
                    : await gateway.GetHistoricalCandlesAsync(request, token);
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
            return result;
        }
        var futures = Fetch("FNO", future.GrowwSymbol!);
        var spot = index is null ? null : Fetch("CASH", index.GrowwSymbol!);
        if (spot != null) await Task.WhenAll(futures, spot);
        var history = await futures;
        var indexHistory = spot == null ? null : await spot;
        if (history.Source != provider || history.IntervalInMinutes != 1 ||
            indexHistory != null && (indexHistory.Source != provider || indexHistory.IntervalInMinutes != 1)) return false;
        // Persist futures first, so observing the new spot never implies a future from the other source.
        if (market == TradingMarketCatalog.Sensex && provider == "Upstox" && pressure != null &&
            indexHistory != null && Current(indexHistory) && !Current(history))
            history = pressure.SupplyMissingFuture(future.TradingSymbol,expected,history);
        await importer.ImportAsync(future, history, now, token);
        bool Current(GrowwHistoricalCandles bars) => bars.Candles.Any(x =>
            GrowwHistoricalCandleImporter.ParseIndiaTimestamp(x.SourceTimestamp) == expected);
        var active = Current(history);
        if (indexHistory != null || !active)
            timings.Record(market.Code, provider, now, spot: false, saved: true, current: active);
        if (indexHistory == null)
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
        if (spot == null)
            await importer.ImportAsync(index!, indexHistory, now, token, expected, expected.AddMinutes(1));
        else
            await importer.ImportAsync(index!, indexHistory, now, token);
        var currentSpot = Current(indexHistory);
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
