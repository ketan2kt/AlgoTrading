using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

// Read-only live sockets under the existing website lease. No order, archive,
// option depth, subscription per user, or per-tick persistence.
internal sealed partial class GrowwDecisionStream(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IGrowwAccessTokenProvider tokens, NiftyDecisionFeed root, TimeProvider clock, ILogger<GrowwDecisionStream> logger)
{
    private readonly GrowwHistoricalFeedTransport transport = new(clients, tokens, clock) { PricesOnly = true };

    internal async Task RunAsync(CancellationToken token)
    {
        var feed = root.For("Groww");
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var started = clock.GetTimestamp();
            var delay = TimeSpan.FromSeconds(1);
            try
            {
                var day = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromMinutes(330)).Date);
                var rows = await InstrumentsAsync(day, token);
                var topics = Select(rows, day);
                if (topics.Length == 0) throw new InvalidOperationException("No current cash instruments.");
                var contract = rows.SingleOrDefault(r => r.Type == InstrumentType.Future &&
                    topics.Any(t => t.Type == InstrumentType.Future && t.ExchangeToken == r.ExchangeToken));
                feed.Track(contract);
                var key = contract == null ? null : "NSE_FO|" + contract.ExchangeToken;
                feed.Bind(key);
                using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
                watchdog.CancelAfter(TimeSpan.FromSeconds(30));
                var connected = 0;
                await transport.ConsumeAsync(topics, (topic, kind, point, received) =>
                {
                    if (Volatile.Read(ref connected) == 0 || watchdog.IsCancellationRequested) return;
                    if (Observe(feed, topic, kind, point, received)) watchdog.CancelAfter(TimeSpan.FromSeconds(30));
                }, () =>
                {
                    Volatile.Write(ref connected, 0);
                    Reset(feed);
                }, _ => Volatile.Write(ref connected, 1), (topic, _, _) =>
                {
                    if (topic.Market == "SENSEX") feed.ResetSensex();
                    else if (topic.Type == InstrumentType.Index) feed.ResetCash();
                    else feed.BindFuture(key);
                }, watchdog.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (clock.GetElapsedTime(started) >= TimeSpan.FromMinutes(1)) failures = 0;
                delay = RetryDelay(error, ++failures);
                Unavailable(logger, error.GetType().Name, delay.TotalSeconds);
            }
            finally { Reset(feed); }
            await Task.Delay(delay, clock, token);
        }
    }

    private static void Reset(NiftyDecisionFeed feed)
    {
        feed.Bind(null);
        feed.ResetSensex();
    }

    private async Task<Instrument[]> InstrumentsAsync(DateOnly day, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        return await db.Instruments.AsNoTracking().Where(i => i.IsActive &&
            (i.Type == InstrumentType.Index && (i.Exchange == "NSE" && i.TradingSymbol == "NIFTY" ||
                i.Exchange == "BSE" && i.TradingSymbol == "SENSEX") ||
            i.Exchange == "NSE" && i.Type == InstrumentType.Future && i.TradingSymbol.StartsWith("NIFTY") &&
                i.ExpiryDate >= day)).ToArrayAsync(token);
    }

    internal static HistoricalFeedInstrument[] Select(Instrument[] rows, DateOnly day)
    {
        static bool Valid(Instrument i) => i.IsActive && !string.IsNullOrWhiteSpace(i.ExchangeToken) &&
            i.ExchangeToken.Length <= 64 && i.ExchangeToken.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        var cash = rows.Where(i => i.Type == InstrumentType.Index && i.Segment == InstrumentSegment.Cash &&
            (i.Exchange == "NSE" && i.TradingSymbol == "NIFTY" ||
             i.Exchange == "BSE" && i.TradingSymbol == "SENSEX") && Valid(i))
            .GroupBy(i => i.Exchange).Where(g => g.Count() == 1).Select(g => g.Single()).ToList();
        var near = rows.Where(i => i.Type == InstrumentType.Future && i.Exchange == "NSE" &&
            i.IsActive && i.TradingSymbol.StartsWith("NIFTY", StringComparison.Ordinal) && i.ExpiryDate >= day)
            .OrderBy(i => i.ExpiryDate).ThenBy(i => i.TradingSymbol, StringComparer.Ordinal).FirstOrDefault();
        if (near?.ExpiryDate is { } expiry && near.LotSize > 0 && Valid(near) &&
            near.TradingSymbol == "NIFTY" + expiry.ToString("yyMMM", CultureInfo.InvariantCulture).ToUpperInvariant() + "FUT" &&
            cash.Any(c => c.Exchange == "NSE")) cash.Add(near);
        return cash.Select(i => new HistoricalFeedInstrument(i.Exchange == "NSE" ? "NIFTY" : "SENSEX", i.Exchange,
            i.Type == InstrumentType.Index ? "CASH" : "FNO", i.ExchangeToken!, i.TradingSymbol,
            i.Type, i.ExpiryDate, null, i.LotSize, i.TickSize)).ToArray();
    }

    internal static bool Observe(NiftyDecisionFeed feed, HistoricalFeedInstrument topic, string kind,
        GrowwFeedPoint point, DateTimeOffset received)
    {
        var stamp = point.SourceAtUtc;
        if (topic.Type == InstrumentType.Future) feed.Receipts.InspectFuture(point.Last, point.Volume);
        feed.Receipts.Arrived(topic.Type == InstrumentType.Future ? "future" :
            topic.Market == "SENSEX" ? NiftyDecisionFeed.SensexKey : NiftyDecisionFeed.CashKey,
            received.ToUnixTimeMilliseconds() - stamp.ToUnixTimeMilliseconds());
        if (stamp > received || received - stamp > TimeSpan.FromSeconds(2)) return false;
        if (kind == "index" && topic.Type == InstrumentType.Index && point.Last is > 0)
        {
            var key = topic.Market == "SENSEX" ? NiftyDecisionFeed.SensexKey : NiftyDecisionFeed.CashKey;
            feed.Print(key, stamp, received, point.Last.Value, null);
            if (key == NiftyDecisionFeed.CashKey) feed.ObserveSpot(stamp, received, point.Last.Value);
            return true;
        }
        if (kind != "price" || topic.Type != InstrumentType.Future || topic.Market != "NIFTY" ||
            topic.Exchange != "NSE" || topic.Segment != "FNO") return false;
        long? total = point.Volume is > 0 and <= long.MaxValue && decimal.Truncate(point.Volume.Value) == point.Volume
            ? (long)point.Volume.Value : null;
        return feed.GrowwFuture("NSE_FO|" + topic.ExchangeToken, stamp, received, point.Last, total);
    }

    internal static TimeSpan RetryDelay(Exception error, int failures) =>
        error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests or
            System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized } or UnauthorizedAccessException
            ? TimeSpan.FromSeconds(30) : UpstoxIndexStreamingService.RetryDelay(failures);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Groww decision prices unavailable ({FailureType}); independent retry in {DelaySeconds}s.")]
    private static partial void Unavailable(ILogger logger, string failureType, double delaySeconds);
}
