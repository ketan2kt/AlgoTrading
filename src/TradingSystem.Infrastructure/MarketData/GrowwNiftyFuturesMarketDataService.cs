using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class GrowwNiftyFuturesMarketDataService(
    IServiceScopeFactory scopeFactory,
    IGrowwReadOnlyGateway gateway,
    GrowwQuoteNormalizer normalizer,
    IOptions<LiveNiftyOptions> options,
    FuturesFeedHealthMonitor feedHealth,
    TimeProvider timeProvider,
    ILogger<GrowwNiftyFuturesMarketDataService> logger) : BackgroundService
{
    private static readonly TimeZoneInfo IndiaTimeZone = FindIndiaTimeZone();
    private readonly Dictionary<string, DateOnly> bootstrapped = new(StringComparer.Ordinal);
    private readonly NiftyClosedMinuteRefresh refresh = new(retrySeconds: 4);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(options.Value.PollIntervalSeconds);
            try
            {
                var now = timeProvider.GetUtcNow();
                if (IsMarketWindow(now)) await ProcessAsync(now, stoppingToken);
                else delay = TimeSpan.FromSeconds(30);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            { break; }
            catch (Exception exception)
            {
                var errorCode = exception is GrowwApiException growwException
                    ? growwException.ErrorCode ?? "GROWW_API_ERROR"
                    : "INTERNAL_FEED_ERROR";
                var errorDetail = exception is GrowwApiException
                    ? exception.Message
                    : "The futures feed encountered an internal processing error.";
                feedHealth.RecordFailure(timeProvider.GetUtcNow(), errorCode, errorDetail);
                LogPollingFailed(logger, exception);
                delay = TimeSpan.FromSeconds(10);
            }
            await Task.Delay(delay, stoppingToken);
        }
    }

    private async Task ProcessAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var indiaNow = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        var session = DateOnly.FromDateTime(indiaNow.Date);
        var index = await db.Instruments.SingleOrDefaultAsync(value =>
            value.Exchange == "NSE" && value.Type == InstrumentType.Index &&
            value.TradingSymbol == "NIFTY" && value.IsActive, cancellationToken);
        var future = await db.Instruments.Where(value => value.Exchange == "NSE" &&
                value.Type == InstrumentType.Future && value.TradingSymbol.StartsWith("NIFTY") &&
                value.ExpiryDate >= session && value.IsActive)
            .OrderBy(value => value.ExpiryDate).ThenBy(value => value.TradingSymbol)
            .FirstOrDefaultAsync(cancellationToken);
        if (index?.GrowwSymbol is null || future?.GrowwSymbol is null) return;

        var sessionStartIndia = indiaNow.Date.AddHours(9).AddMinutes(15);
        var sessionStart = new DateTimeOffset(sessionStartIndia,
            IndiaTimeZone.GetUtcOffset(sessionStartIndia)).ToUniversalTime();
        var historyRefreshed = false;
        var provider = PaperDataSource.Of(gateway);
        var close = NiftyClosedMinuteRefresh.CloseAt(now);
        if (close > sessionStart && refresh.Begin(now, provider))
        {
            var importer = scope.ServiceProvider.GetRequiredService<GrowwHistoricalCandleImporter>();
            var bootstrap = bootstrapped.GetValueOrDefault(provider) != session;
            var needSpot = bootstrap || provider == "Upstox";
            // Independent gateway reads; a single DbContext still imports sequentially.
            var futureTask = gateway.GetHistoricalCandlesAsync(new("NSE", "FNO",
                future.GrowwSymbol, sessionStart, now, "1minute"), cancellationToken);
            var spotTask = needSpot ? gateway.GetHistoricalCandlesAsync(new("NSE", "CASH",
                index.GrowwSymbol, bootstrap ? sessionStart.AddDays(-7) : sessionStart, now, "1minute"),
                cancellationToken) : null;
            if (spotTask is not null) await Task.WhenAll(futureTask, spotTask);
            var futureHistory = await futureTask;
            await importer.ImportAsync(future, futureHistory, now, cancellationToken);
            historyRefreshed = true;
            var expectedOpen = TimeZoneInfo.ConvertTime(close.AddMinutes(-1), IndiaTimeZone)
                .ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            var current = futureHistory.Source == provider && futureHistory.Candles.Any(x => x.SourceTimestamp == expectedOpen);
            if (spotTask is not null)
            {
                var indexHistory = await spotTask;
                await importer.ImportAsync(index, indexHistory, now, cancellationToken);
                if (bootstrap && indexHistory.Source == provider && indexHistory.Candles.Count > 0)
                    bootstrapped[provider] = session;
                current &= indexHistory.Source == provider && indexHistory.Candles.Any(x => x.SourceTimestamp == expectedOpen);
            }
            if (current && PaperDataSource.Of(gateway) == provider) refresh.Confirm();
        }

        var quote = await gateway.GetQuoteAsync(new("NSE", "FNO", future.TradingSymbol),
            cancellationToken);
        var observation = normalizer.Normalize(future.Id, quote, timeProvider.GetUtcNow());
        var processor = scope.ServiceProvider.GetRequiredService<MarketDataProcessor>();
        var result = await processor.ProcessAsync(observation, cancellationToken,
            aggregateCandles: false);
        if (historyRefreshed || result.Validation.Accepted)
            feedHealth.RecordSuccess(now);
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
        Message = "Groww Nifty futures confirmation feed is not ready; paper entries remain blocked.")]
    private static partial void LogPollingFailed(ILogger logger, Exception exception);
}
