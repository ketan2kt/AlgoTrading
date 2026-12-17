using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed record FuturesDisplayContract(string Market, string Symbol, SensexPressureLeg? Option = null);
internal interface IFuturesDisplaySubscriptions
{
    IReadOnlyDictionary<string, FuturesDisplayContract> Subscriptions();
    SensexPressureChain? SensexOptions => null;
}

// Runs only under the existing display-owner lease. Concurrent Groww stream for
// two price + two depth topics. No archive, trading publisher or order path.
internal sealed partial class WorkspaceFuturesStream(IServiceScopeFactory scopes, UpstoxPaperDataClient catalog,
    GrowwHistoricalFeedTransport groww, WorkspaceFuturesPressureCache pressure,
    TimeProvider clock, ILogger<WorkspaceFuturesStream> logger) : IFuturesDisplaySubscriptions
{
    private volatile Instrument[] instruments = [];
    public SensexPressureChain? SensexOptions => catalog.SensexOptions;
    private static readonly (string Market, string Exchange, string Symbol)[] Markets =
        [("nifty", "NSE", "NIFTY"), ("sensex", "BSE", "SENSEX")];

    internal static string? Market(Instrument instrument, DateOnly today)
    {
        if (!instrument.IsActive || instrument.Type != InstrumentType.Future || instrument.LotSize <= 0 ||
            instrument.ExpiryDate is not { } expiry || expiry < today ||
            string.IsNullOrWhiteSpace(instrument.ExchangeToken)) return null;
        var suffix = expiry.ToString("yyMMM", CultureInfo.InvariantCulture).ToUpperInvariant() + "FUT";
        foreach (var item in Markets)
            if (instrument.Exchange == item.Exchange && instrument.TradingSymbol == item.Symbol + suffix)
                return item.Market;
        return null;
    }

    public IReadOnlyDictionary<string, FuturesDisplayContract> Subscriptions()
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(WorkspaceFuturesPressureCache.India).Date);
        var result = new Dictionary<string, FuturesDisplayContract>(StringComparer.Ordinal);
        foreach (var instrument in instruments)
            if (Market(instrument, today) is { } market && catalog.CachedDerivativeKey(instrument) is { } key)
                result[key] = new(market, instrument.TradingSymbol);
        return result;
    }

    private async Task<Instrument[]> ResolveAsync(DateOnly today, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var candidates = await db.Instruments.AsNoTracking().Where(x => x.IsActive &&
            x.Type == InstrumentType.Future && x.ExpiryDate >= today &&
            (x.Exchange == "BSE" && x.TradingSymbol.StartsWith("SENSEX") ||
             x.Exchange == "NSE" && (x.TradingSymbol.StartsWith("NIFTY"))))
            .OrderBy(x => x.ExpiryDate).ToArrayAsync(token);
        return candidates.Where(x => Market(x, today) != null).DistinctBy(x => Market(x, today)).ToArray();
    }

    internal static Instrument[] Missing(Instrument[] active, Instrument[] candidates, DateOnly today) =>
        candidates.Where(i => Market(i, today) is { } market && !active.Any(a => Market(a, today) == market))
            .DistinctBy(i => Market(i, today)).ToArray();

    internal async Task RunAsync(CancellationToken token)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(WorkspaceFuturesPressureCache.India).Date);
        instruments = [];
        HistoricalFeedInstrument[] Topics(Instrument[] items) => items.Select(i => new HistoricalFeedInstrument(
            Market(i, today)!, i.Exchange, "FNO", i.ExchangeToken!, i.TradingSymbol, i.Type, i.ExpiryDate,
            null, i.LotSize, i.TickSize)).ToArray();

        async Task<HistoricalFeedInstrument[]> AddMissingAsync(CancellationToken session)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var extra = Missing(instruments, await ResolveAsync(today,timeout.Token), today);
                if (extra.Length > 0) instruments = [.. instruments, .. extra];
                return Topics(extra);
            }
            catch (Exception e) when (!session.IsCancellationRequested)
            {
                Unavailable(logger,e.GetType().Name);
                return [];
            }
        }

        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (instruments.Length == 0) instruments = await ResolveAsync(today, token);
                if (instruments.Length > 0)
                {
                    await groww.ConsumeAsync(Topics(instruments), (i, kind, point, at) => ObserveGroww(pressure, i, kind, point, at),
                        () => pressure.Reset("Groww"),
                        _ => failures = 0, (instrument, kind, at) => pressure.InvalidateGroww(instrument.Market, kind, at),
                        AddMissingAsync, token, (instrument, kind, at) =>
                            pressure.Renew(instrument.Market, instrument.TradingSymbol, "Groww", kind, at),
                        pressure.QuietGroww);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception e) { Unavailable(logger, e.GetType().Name); }
            finally { pressure.Reset("Groww"); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(300, 30 * ++failures)), clock, token);
        }
    }

    internal static void ObserveGroww(WorkspaceFuturesPressureCache pressure, HistoricalFeedInstrument instrument,
        string kind, GrowwFeedPoint point, DateTimeOffset received)
    {
        if (kind == "depth")
            pressure.Observe(instrument.Market, instrument.TradingSymbol, "Groww", received,
                null, null, null, null, point.SourceAtUtc, point.BidQuantity > 0 ? point.Bid : null,
                point.OfferQuantity > 0 ? point.Offer : null,
                bidSize: point.BidQuantity, askSize: point.OfferQuantity, second: point.SecondLevel);
        else if (kind == "price")
            pressure.Observe(instrument.Market, instrument.TradingSymbol, "Groww", received,
                point.SourceAtUtc, point.Last, point.Volume, null, null, null, null, instrument.LotSize);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Groww futures pressure unavailable ({FailureType}); retrying independently.")]
    private static partial void Unavailable(ILogger logger, string failureType);
}
