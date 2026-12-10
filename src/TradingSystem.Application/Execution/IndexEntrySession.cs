using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Entry strategies run on the normal Indian cash session. A provider may also
// publish pre-open and post-close candles; those are not support, resistance,
// or the previous regular session's final intraday bar. Never delete the data.
public static class IndexEntrySession
{
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);
    private static readonly TimeSpan OpenUtc = SensexStalledTrendEntryPolicy.CashSessionOpen.ToTimeSpan() - India;
    private static readonly TimeSpan CloseUtc = new TimeSpan(15,30,0) - India;
    public static DateTimeOffset Start(DateOnly day) =>
        new DateTimeOffset(day.ToDateTime(SensexStalledTrendEntryPolicy.CashSessionOpen), India).ToUniversalTime();
    public static bool Regular(DateTimeOffset stamp) =>
        stamp.UtcDateTime.TimeOfDay >= OpenUtc && stamp.UtcDateTime.TimeOfDay < CloseUtc;
    // Keep the predicate in SQL and ahead of Take: discarding rows afterwards
    // silently loses the first part of Bank's previous session.
    public static IQueryable<Candle> RegularEntryHours(this IQueryable<Candle> query) =>
        query.Where(c=>c.OpenTimeUtc.UtcDateTime.TimeOfDay >= OpenUtc && c.OpenTimeUtc.UtcDateTime.TimeOfDay < CloseUtc);
}
