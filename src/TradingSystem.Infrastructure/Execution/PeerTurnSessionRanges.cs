using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// Warm once per session on a separate scope. An absent reference never waits on
// an external history request on the position-management or entry decision path.
internal sealed partial class PeerTurnSessionRanges(IServiceScopeFactory scopes,
    IHostApplicationLifetime lifetime, TimeProvider clock, ILogger<PeerTurnSessionRanges> logger)
{
    internal sealed record Reference(DateTimeOffset Open, Guid Nifty, Guid Sensex,
        decimal NiftyRange, decimal SensexRange);
    internal sealed record Coverage(DateTimeOffset Open, int NiftyDays, int SensexDays,
        DateOnly[] Shared, string Stage);
    private volatile Coverage? coverage;
    internal Coverage? Status(DateTimeOffset open) => coverage is { } current && current.Open == open ? current : null;

    // Only the cache's single loader mutates these ranges. Readers see snapshots,
    // never dictionaries. Keep partial progress across deadlines, not across sessions.
    private sealed record History(DateTimeOffset Open, Guid Nifty, Guid Sensex)
    {
        internal Dictionary<DateOnly, decimal>[] Daily { get; } = [new(), new()];
        internal bool ReadStored { get; set; }
        internal Coverage Snapshot(string stage) => new(Open, Daily[0].Count, Daily[1].Count,
            Daily[0].Keys.Intersect(Daily[1].Keys).OrderDescending().Take(20).ToArray(), stage);
    }
    private History? history;
    private readonly EntryReferenceCache<DateTimeOffset, Reference> cache = new(clock);
    internal Reference? Get(DateTimeOffset open) =>
        cache.Get(open, () => LoadAsync(open, lifetime.ApplicationStopping));

    private async Task<Reference?> LoadAsync(DateTimeOffset open, CancellationToken stopping)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            budget.CancelAfter(TimeSpan.FromSeconds(90));
            var token = budget.Token;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var instruments = await db.Instruments.AsNoTracking().Where(x => x.Type == InstrumentType.Index && x.IsActive &&
                (x.Exchange == "NSE" && x.TradingSymbol == "NIFTY" ||
                 x.Exchange == "BSE" && x.TradingSymbol == "SENSEX")).ToDictionaryAsync(x => x.TradingSymbol, token);
            if (instruments.Count != 2)
            {
                coverage = new(open, 0, 0, [], "MissingIndex");
                return null;
            }
            Instrument[] pair = [instruments["NIFTY"], instruments["SENSEX"]];
            var ids = pair.Select(i => i.Id).ToArray();
            if (history == null || history.Open != open || history.Nifty != ids[0] || history.Sensex != ids[1])
                history = new(open, ids[0], ids[1]);
            var book = history;
            var daily = book.Daily;
            if (!book.ReadStored)
            {
                coverage = book.Snapshot("ReadingStored");
                var start = open.AddDays(-48);
                var stored = await db.Candles.AsNoTracking().RegularEntryHours().Where(c => ids.Contains(c.InstrumentId) &&
                        (c.Source == "Groww" || c.Source == "Upstox") && c.IntervalSeconds == 60 &&
                        c.OpenTimeUtc >= start && c.OpenTimeUtc < open)
                    .Select(c => new { c.InstrumentId, c.Source, c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close })
                    .ToArrayAsync(token);
                for (int j = 0; j < pair.Length; j++)
                {
                    var complete = new SortedDictionary<DateOnly, StrategyPriceBar[]>();
                    foreach (var group in stored.Where(x => x.InstrumentId == ids[j])
                                 .GroupBy(x => x.Source).OrderBy(g => g.Key, StringComparer.Ordinal))
                        NiftyMomentumHistory.Merge(complete, group.Select(c =>
                            new StrategyPriceBar(c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close)), open);
                    foreach (var (date, bars) in complete)
                        daily[j].TryAdd(date, bars.Max(b => b.High) - bars.Min(b => b.Low));
                }
                book.ReadStored = true;
            }
            bool Ready(DateOnly[] days) => days.Length == 20 && IndexEntrySession.Start(days[0]) >= open.AddDays(-7);
            coverage = book.Snapshot("Checking");
            if (!Ready(coverage.Shared))
            {
                var primary = scope.ServiceProvider.GetRequiredService<IGrowwReadOnlyGateway>();
                var backup = scope.ServiceProvider.GetService<UpstoxPaperDataClient>();
                for (int week = 0; week < 7; week++)
                {
                    var from = open.AddDays(-7 * (week + 1));
                    var until = from.AddDays(7).AddMinutes(-1);
                    for (int j = 0; j < pair.Length; j++)
                    {
                        var inst = pair[j];
                        if (string.IsNullOrWhiteSpace(inst.GrowwSymbol)) continue;
                        coverage = book.Snapshot("Recovering" + inst.TradingSymbol);
                        var req = new GrowwHistoricalCandleRequest(inst.Exchange, "CASH", inst.GrowwSymbol, from, until, "1minute");
                        var ranges = daily[j];
                        await EntryReferenceRecovery.WeekAsync(req, primary.GetHistoricalCandlesAsync,
                            backup?.Enabled == true ? (r, ct) => backup.GetHistoryAsync(r, ct) : null,
                            token, ranges, (day, range) => ranges.TryAdd(day, range));
                    }
                    coverage = book.Snapshot("Checking");
                    if (Ready(coverage.Shared) && IndexEntrySession.Start(coverage.Shared[^1]) >= from) break;
                }
            }
            var dates = coverage.Shared;
            if (!Ready(dates))
            {
                coverage = book.Snapshot("Incomplete");
                return null;
            }
            decimal Median(int j)
            {
                var z = dates.Select(d => daily[j][d]).Order().ToArray();
                return (z[9] + z[10]) / 2;
            }
            var reference = new Reference(open, ids[0], ids[1], Median(0), Median(1));
            coverage = book.Snapshot("Ready");
            return reference;
        }
        catch (Exception e) when (!stopping.IsCancellationRequested)
        {
            var reason = e.GetType().Name;
            coverage = history != null && history.Open == open ? history.Snapshot(reason) : new(open, 0, 0, [], reason);
            Unavailable(logger, reason);
            return null;
        }
    }
    [LoggerMessage(Level=LogLevel.Warning,Message="Nifty peer-turn reference unavailable ({Reason}); other entries are unaffected.")]
    private static partial void Unavailable(ILogger logger,string reason);
}
