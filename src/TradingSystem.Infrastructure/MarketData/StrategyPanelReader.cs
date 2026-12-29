using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed class StrategyPanelReader(TradingDbContext db, TimeProvider clock, IMemoryCache cache)
    : IStrategyPanelReader
{
    private static DateTimeOffset Midnight(DateOnly day) =>
        new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromMinutes(330)).ToUniversalTime();

    private static DateOnly LocalDay(DateTimeOffset now) => DateOnly.FromDateTime(now.UtcDateTime.AddMinutes(330));

    public async Task<DailyShadowExecution[]> EntriesAsync(string market, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var start = Midnight(LocalDay(now));
        var json = await db.AuditLogs.AsNoTracking()
            .Where(x => x.EntityType == "PaperEntry" && x.Action == ShadowExecutionMonitor.ActionName &&
                x.OccurredAtUtc >= start && x.OccurredAtUtc <= now)
            .Select(x => x.AfterJson).ToArrayAsync(token);
        return EfDailyTradingDiagnosticsReader.ReadShadow(json, [market.ToUpperInvariant()])
            .Where(x => x.Strategy == "Intraday").ToArray();
    }

    public async Task<StrategyBoard> BoardAsync(string market, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var today = LocalDay(now);
        var key = ("paper-board", market, today);
        if (cache.TryGetValue(key, out StrategyBoard? hit) && hit != null) return hit;
        // Same calendar (including idle sessions) and closed paper ledger as the desk.
        var days = await EfDailyTradingDiagnosticsReader.SessionDatesQuery(db, Midnight(today.AddDays(-120)), now)
            .OrderByDescending(x => x).Take(30).ToListAsync(token);
        if (days.Count == 0) return new(0, now, []);
        var start = Midnight(days[^1]);
        var rows = await EfTradingWorkspaceReader.CompletedPositionRows(
                db.MarketPaperPositions.AsNoTracking(), market, start, now)
            .Select(p => new Close(p.Strategy, p.ClosedAtUtc!.Value, p.RealisedPnl)).ToListAsync(token);
        if (market == "nifty")
        {
            var regular = await (from result in db.PaperTradeResults.AsNoTracking()
                join signal in db.Signals.AsNoTracking() on result.SignalId equals signal.Id
                join index in db.Instruments.AsNoTracking() on signal.InstrumentId equals index.Id
                where index.TradingSymbol == "NIFTY" && result.ClosedAtUtc >= start && result.ClosedAtUtc < now
                select new Close(signal.Fingerprint, result.ClosedAtUtc, result.RealisedPnl)).ToListAsync(token);
            rows.AddRange(regular);
        }
        return cache.Set(key, new StrategyBoard(days.Count, now, Summarize(rows)), TimeSpan.FromSeconds(45));
    }

    internal sealed record Close(string Setup, DateTimeOffset Time, decimal Net);

    internal static StrategyStanding[] Summarize(IEnumerable<Close> rows) => rows
        .GroupBy(x => StrategyEvaluationContext.SetupId(x.Setup.Split(':', '|')[0]))
        .Select(group =>
        {
            decimal net = 0, peak = 0, drawdown = 0;
            foreach (var time in group.GroupBy(x => x.Time).OrderBy(x => x.Key))
            {
                net += time.Sum(x => x.Net);
                peak = Math.Max(peak, net);
                drawdown = Math.Max(drawdown, peak - net);
            }
            return new StrategyStanding(group.Key, group.Count(), group.Count(x => x.Net > 0), net, drawdown);
        }).OrderByDescending(x => x.Net).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
}
