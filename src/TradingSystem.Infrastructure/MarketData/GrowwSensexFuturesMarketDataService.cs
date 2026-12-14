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
/// Maintains the current Sensex futures candle stream used for volume confirmation and VWAP.
/// The cash index itself has no useful traded volume, so substituting its zero volume makes
/// every Sensex volume rule and VWAP audit misleading.
/// </summary>
internal sealed partial class GrowwSensexFuturesMarketDataService(
    IServiceScopeFactory scopeFactory,
    IGrowwReadOnlyGateway gateway,
    GrowwQuoteNormalizer normalizer,
    IOptions<LiveNiftyOptions> options,
    TimeProvider timeProvider,
    ILogger<GrowwSensexFuturesMarketDataService> logger) : BackgroundService
{
    private static readonly TimeZoneInfo IndiaTimeZone = FindIndiaTimeZone();
    private readonly Dictionary<string, DateTimeOffset> lastBankQuoteUtc = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        await Task.WhenAll(RunQuotesAsync(stoppingToken),
            RunMinutesAsync(TradingMarketCatalog.Sensex, stoppingToken),
            RunMinutesAsync(TradingMarketCatalog.BankNifty, stoppingToken));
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
                    // One provider/contract failure must not suppress the other
                    // market's confirmation feed for the entire polling cycle.
                    await FuturesFeedPollingCycle.RunAsync(async market =>
                    {
                        if (market.Code == TradingMarketCatalog.BankNifty.Code &&
                            lastBankQuoteUtc.TryGetValue(market.Code, out var last) &&
                            now - last < TimeSpan.FromSeconds(30)) return;
                        try { await ProcessAsync(market, now, stoppingToken); }
                        finally
                        {
                            if (market.Code == TradingMarketCatalog.BankNifty.Code)
                                lastBankQuoteUtc[market.Code] = timeProvider.GetUtcNow();
                        }
                    }, exception => LogPollingFailed(logger, exception), stoppingToken);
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
        var observation = normalizer.Normalize(future.Id, quote, timeProvider.GetUtcNow());
        await scope.ServiceProvider.GetRequiredService<MarketDataProcessor>()
            .ProcessAsync(observation, cancellationToken, aggregateCandles: false);
    }

    // Neither a slow quote request nor another index should consume the 12s decision window.
    // The timer only checks the in-memory gate; no per-second database or broker polling.
    private async Task RunMinutesAsync(TradingMarketDefinition market, CancellationToken token)
    {
        var gate = new NiftyClosedMinuteRefresh(retrySeconds: 4);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), timeProvider);
        while (await timer.WaitForNextTickAsync(token))
        {
            var now = timeProvider.GetUtcNow();
            if (!IsMarketWindow(now)) continue;
            var india = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
            var start = new DateTimeOffset(india.Date.AddHours(9).AddMinutes(15), india.Offset).ToUniversalTime();
            var provider = PaperDataSource.Of(gateway, market.Code);
            if (NiftyClosedMinuteRefresh.CloseAt(now) <= start || !gate.Begin(now, provider)) continue;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Allow the gateway's 5s primary timeout to fall through to the verified backup.
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var day = DateOnly.FromDateTime(india.Date);
                var future = await db.Instruments.AsNoTracking().Where(i => i.Exchange == market.Exchange &&
                    i.Type == InstrumentType.Future && i.TradingSymbol.StartsWith(market.ExecutionUnderlying) &&
                    i.ExpiryDate >= day && i.IsActive).OrderBy(i => i.ExpiryDate).ThenBy(i => i.TradingSymbol)
                    .FirstOrDefaultAsync(timeout.Token);
                if (future?.GrowwSymbol is null) continue;
                // Groww spot is aggregated natively. Upstox spot needs a native closed bar too.
                var index = provider == "Upstox" ? await db.Instruments.AsNoTracking().SingleOrDefaultAsync(i =>
                    i.Exchange == market.Exchange && i.Type == InstrumentType.Index && i.IsActive &&
                    i.TradingSymbol == market.UnderlyingSymbol, timeout.Token) : null;
                if (provider == "Upstox" && index?.GrowwSymbol is null) continue;
                if (await RefreshPairAsync(market, future, index, provider, start, now,
                    scope.ServiceProvider.GetRequiredService<GrowwHistoricalCandleImporter>(), timeout.Token)
                    && PaperDataSource.Of(gateway, market.Code) == provider) gate.Confirm();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { LogPollingFailed(logger, error); }
        }
    }

    private async Task<bool> RefreshPairAsync(TradingMarketDefinition market, Instrument future, Instrument? index,
        string provider, DateTimeOffset start, DateTimeOffset now, GrowwHistoricalCandleImporter importer,
        CancellationToken token)
    {
        var futures = gateway.GetHistoricalCandlesAsync(new(market.Exchange, "FNO",
            future.GrowwSymbol!, start, now, "1minute"), token);
        var spot = index is null ? null : gateway.GetHistoricalCandlesAsync(new(market.Exchange, "CASH",
            index.GrowwSymbol!, start, now, "1minute"), token);
        if (spot != null) await Task.WhenAll(futures, spot);
        var history = await futures;
        var indexHistory = spot == null ? null : await spot;
        if (history.Source != provider || history.IntervalInMinutes != 1 ||
            indexHistory != null && (indexHistory.Source != provider || indexHistory.IntervalInMinutes != 1)) return false;
        // Persist futures first, so observing the new spot never implies a future from the other source.
        await importer.ImportAsync(future, history, now, token);
        if (indexHistory != null) await importer.ImportAsync(index!, indexHistory, now, token);
        var expected = NiftyClosedMinuteRefresh.CloseAt(now).AddMinutes(-1);
        bool Current(GrowwHistoricalCandles bars) => bars.Candles.Any(x =>
            GrowwHistoricalCandleImporter.ParseIndiaTimestamp(x.SourceTimestamp) == expected);
        return Current(history) && (indexHistory == null || Current(indexHistory));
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
        Message = "Groww Sensex futures confirmation polling failed.")]
    private static partial void LogPollingFailed(ILogger logger, Exception exception);
}
