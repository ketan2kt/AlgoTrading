using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// A prior-day snapshot, not a history download in the decision/management loop.
// The forecast compares today's displacement with 20 earlier displacements,
// each normalized against the 20 full days preceding that day.
internal sealed partial class NiftyMomentumHistory(IServiceScopeFactory scopes, TimeProvider clock,
    IHostApplicationLifetime lifetime, ILogger<NiftyMomentumHistory> logger)
{
    private readonly object sync = new();
    internal sealed record Snapshot(NiftyMomentumPolicy.Reference[] Blocks, NiftyForecastDay[] PriorDays);
    private Task<Snapshot?>? pending;
    private DateTimeOffset session, attempted;
    private Guid instrument;

    internal Snapshot? Get(DateTimeOffset open, Guid id)
    {
        lock (sync)
        {
            var same = open == session && id == instrument;
            if (same && pending is { IsCompletedSuccessfully: true, Result: { } result }) return result;
            if (pending is { IsCompleted: false } || same && clock.GetUtcNow() - attempted < TimeSpan.FromMinutes(30))
                return null;
            session = open;
            instrument = id;
            attempted = clock.GetUtcNow();
            pending = Task.Run(() => LoadAsync(open, id), CancellationToken.None);
            return null;
        }
    }

    private async Task<Snapshot?> LoadAsync(DateTimeOffset open, Guid id)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            budget.CancelAfter(TimeSpan.FromSeconds(90));
            var token = budget.Token;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var since = open.AddDays(-77);
            var rows = await db.Candles.AsNoTracking().Where(c => c.InstrumentId == id && c.IntervalSeconds == 60 &&
                    c.OpenTimeUtc >= since && c.OpenTimeUtc < open && (c.Source == "Groww" || c.Source == "Upstox"))
                .RegularEntryHours().Select(c => new { c.Source, c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close })
                .ToArrayAsync(token);
            var days = new SortedDictionary<DateOnly, StrategyPriceBar[]>();
            foreach (var group in rows.GroupBy(r => r.Source).OrderBy(g => g.Key, StringComparer.Ordinal))
                Merge(days, group.Select(c => new StrategyPriceBar(c.OpenTimeUtc, c.Open, c.High, c.Low, c.Close)), open);

            if (days.Count < 40 || IndexEntrySession.Start(days.Keys.Last()) < open.AddDays(-7))
            {
                var symbol = await db.Instruments.AsNoTracking().Where(x => x.Id == id)
                    .Select(x => x.GrowwSymbol).SingleAsync(token);
                if (string.IsNullOrWhiteSpace(symbol)) return null;
                var gateway = scope.ServiceProvider.GetRequiredService<IGrowwReadOnlyGateway>();
                var backup = scope.ServiceProvider.GetService<UpstoxPaperDataClient>();
                for (int week = 0; week < 11; week++)
                {
                    var from = open.AddDays(-7 * (week + 1));
                    var until = from.AddDays(7).AddMinutes(-1);
                    var req = new GrowwHistoricalCandleRequest("NSE", "CASH", symbol, from, until, "1minute");
                    GrowwHistoricalCandles data;
                    try { data = await gateway.GetHistoricalCandlesAsync(req, token); }
                    catch (Exception) when (!token.IsCancellationRequested && backup?.Enabled == true)
                    { data = await backup.GetHistoryAsync(req, token); }
                    if (data.IntervalInMinutes == 1)
                        Merge(days, data.Candles.Select(c => new StrategyPriceBar(
                            GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp),
                            c.Open, c.High, c.Low, c.Close)), open);
                    if (days.Count >= 40 && IndexEntrySession.Start(days.Keys.Reverse().ElementAt(39)) >= from) break;
                }
            }
            if (days.Count < 40 || IndexEntrySession.Start(days.Keys.Last()) < open.AddDays(-7)) return null;
            return new(Build(days.Values.TakeLast(40).ToArray()), days.Values.TakeLast(12)
                .Select(b => new NiftyForecastDay(b[0].Open, b.Max(x => x.High),
                    b.Min(x => x.Low), b[^1].Close)).ToArray());
        }
        catch (Exception e)
        {
            Unavailable(logger, e.GetType().Name);
            return null;
        }
    }

    internal static void Merge(SortedDictionary<DateOnly, StrategyPriceBar[]> days,
        IEnumerable<StrategyPriceBar> source, DateTimeOffset open)
    {
        foreach (var group in source.Where(c => c.OpenTimeUtc < open && IndexEntrySession.Regular(c.OpenTimeUtc))
                     .GroupBy(c => DateOnly.FromDateTime(c.OpenTimeUtc.UtcDateTime)))
        {
            if (days.ContainsKey(group.Key)) continue;
            var bars = group.OrderBy(x => x.OpenTimeUtc).ToArray();
            if (bars.Length != 375 || bars.Where((b, t) =>
                    b.OpenTimeUtc != IndexEntrySession.Start(group.Key).AddMinutes(t) || b.Low <= 0 ||
                    b.High < Math.Max(b.Open, b.Close) || b.Low > Math.Min(b.Open, b.Close)).Any()) continue;
            if (bars.Max(b => b.High) > bars.Min(b => b.Low)) days.Add(group.Key, bars);
        }
    }

    internal static NiftyMomentumPolicy.Reference[] Build(StrategyPriceBar[][] days)
    {
        static decimal Median(IEnumerable<decimal> values)
        {
            var sorted = values.Order().ToArray();
            return (sorted[9] + sorted[10]) / 2;
        }
        var ranges = days.Select(x => x.Max(b => b.High) - x.Min(b => b.Low)).ToArray();
        var normal = Enumerable.Range(0, 21).Select(i => Median(ranges.Skip(i).Take(20))).ToArray();
        return Enumerable.Range(1, 65).Select(block => new NiftyMomentumPolicy.Reference(
            normal[20], days[^1][^1].Close, Median(Enumerable.Range(0, 20).Select(j =>
                Math.Abs(days[j + 20][5 * block - 1].Close - days[j + 20][0].Open) / normal[j])))).ToArray();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nifty momentum history unavailable ({Reason})")]
    private static partial void Unavailable(ILogger logger, string reason);
}
