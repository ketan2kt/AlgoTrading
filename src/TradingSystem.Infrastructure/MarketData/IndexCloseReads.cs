using Microsoft.EntityFrameworkCore;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

// Compile the same parameterized reads before the first live decision. No
// cached rows: contract, source, session and closed-bar bounds are read anew.
internal static class IndexCloseReads
{
    internal static Task<Instrument?> FrontAsync(TradingDbContext db, TradingMarketDefinition market,
        DateOnly day, CancellationToken token) =>
        db.Instruments.AsNoTracking().Where(i => i.Exchange == market.Exchange &&
            i.Type == InstrumentType.Future && i.TradingSymbol.StartsWith(market.ExecutionUnderlying) &&
            i.ExpiryDate >= day && i.IsActive)
            .OrderBy(i => i.ExpiryDate).ThenBy(i => i.TradingSymbol).FirstOrDefaultAsync(token);

    internal static Task<List<Candle>> NiftyAsync(TradingDbContext db, Guid cash, Guid future,
        string source, int interval, DateTimeOffset start, DateTimeOffset end, DateTimeOffset latest,
        CancellationToken token) =>
        db.Candles.AsNoTracking().Where(c => (c.InstrumentId == cash || c.InstrumentId == future) &&
            c.Source == source && c.IntervalSeconds == interval && c.OpenTimeUtc >= start &&
            c.OpenTimeUtc < end && c.OpenTimeUtc <= latest)
            .OrderBy(c => c.OpenTimeUtc).ToListAsync(token);

    internal static Task<List<Candle>> SensexFutureAsync(TradingDbContext db, Guid future,
        string source, int interval, DateTimeOffset start, DateTimeOffset latest, CancellationToken token) =>
        db.Candles.AsNoTracking().Where(c => c.InstrumentId == future && c.IntervalSeconds == interval &&
            c.Source == source && c.OpenTimeUtc >= start && c.OpenTimeUtc <= latest)
            .OrderByDescending(c => c.OpenTimeUtc).Take(40)
            .OrderBy(c => c.OpenTimeUtc).ToListAsync(token);

    internal static async Task PrimeAsync(TradingDbContext db, CancellationToken token)
    {
        var at = DateTimeOffset.UnixEpoch;
        _ = await FrontAsync(db, TradingMarketCatalog.Nifty, DateOnly.MaxValue, token);
        _ = await SensexFutureAsync(db, Guid.Empty, "Groww", 60, at, at, token);
        _ = await NiftyAsync(db, Guid.Empty, Guid.Empty, "Groww", 60, at, at, at, token);
    }
}
