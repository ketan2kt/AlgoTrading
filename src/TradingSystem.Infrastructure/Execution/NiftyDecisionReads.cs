using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// After resuming an already decided minute, compile the same three query
// shapes off the clock. Do not cache a result, position or cooldown decision.
internal static class NiftyDecisionReads
{
    internal sealed record Completed(string Fingerprint, DateTimeOffset MarketDataTimestampUtc);

    internal static Task<List<StrategyPriceBar>> PreviousAsync(TradingDbContext db, Guid instrumentId, string source,
        int interval, DateTimeOffset sessionStart, CancellationToken cancellationToken) =>
        db.Candles.AsNoTracking().Where(value =>
                value.InstrumentId == instrumentId && value.Source == source &&
                value.IntervalSeconds == interval &&
                value.OpenTimeUtc < sessionStart)
            .OrderByDescending(value => value.OpenTimeUtc).Take(2500)
            .OrderBy(value => value.OpenTimeUtc)
            .Select(c => new StrategyPriceBar(c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close, 0m))
            .ToListAsync(cancellationToken);

    internal static Task<Dictionary<string, int>> CountsAsync(TradingDbContext db, DateTimeOffset sessionStart,
        DateTimeOffset sessionEnd, CancellationToken cancellationToken) =>
        db.StrategyEvaluations.AsNoTracking()
            .Where(value => value.CandleTimeUtc >= sessionStart && value.CandleTimeUtc < sessionEnd &&
                            value.Outcome == "PaperPositionOpened")
            .GroupBy(value => value.StrategyCode)
            .ToDictionaryAsync(group => group.Key, group => group.Count(), cancellationToken);

    internal static Task<Completed[]> ResultsAsync(TradingDbContext db, Guid instrumentId, DateTimeOffset sessionStart,
        DateTimeOffset sessionEnd, CancellationToken cancellationToken) =>
        (from result in db.PaperTradeResults.AsNoTracking()
            join priorSignal in db.Signals.AsNoTracking() on result.SignalId equals priorSignal.Id
            where priorSignal.InstrumentId == instrumentId &&
                  priorSignal.MarketDataTimestampUtc >= sessionStart &&
                  priorSignal.MarketDataTimestampUtc < sessionEnd
            orderby priorSignal.MarketDataTimestampUtc descending
            select new Completed(priorSignal.Fingerprint, priorSignal.MarketDataTimestampUtc)).ToArrayAsync(cancellationToken);

    internal static async Task PrimeAsync(TradingDbContext db, CancellationToken token)
    {
        var start = DateTimeOffset.UnixEpoch;
        _ = await PreviousAsync(db, Guid.Empty, "Groww", 60, start, token);
        _ = await CountsAsync(db, start, start, token);
        _ = await ResultsAsync(db, Guid.Empty, start, start, token);
    }
}
