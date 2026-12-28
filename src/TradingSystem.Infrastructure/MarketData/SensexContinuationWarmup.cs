using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

// Subscribe ahead of the potential setup, not after we need its opening tick.
// One rolling strip of the nearest non-expiring weekly contracts; no quote polling.
internal sealed partial class SensexContinuationWarmup(IServiceScopeFactory scopes, UpstoxPaperDataClient catalog,
    SensexContinuationFeed feed, IOptions<AutomatedPaperTradingOptions> options,
    TimeProvider clock, ILogger<SensexContinuationWarmup> logger) : BackgroundService
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Sensex option strip refresh unavailable: {Failure}")]
    private static partial void RefreshFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sensex forecast needs refresh: session {Session} covered={Covered}, less than 21 days of coverage left.")]
    private static partial void CoverageWarning(ILogger logger, DateOnly session, bool covered);

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (!options.Value.Enabled || !catalog.Enabled) return;
        DateOnly? checkedDate = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        do
        {
            try
            {
                var now = clock.GetUtcNow();
                var india = now.ToOffset(TimeSpan.FromMinutes(330));
                var date = DateOnly.FromDateTime(india.Date);
                if (checkedDate != date)
                {
                    checkedDate = date;
                    var forecast = ContinuationForecast.Packaged;
                    if (!forecast.Supports(date) || !forecast.Supports(date.AddDays(21)))
                        CoverageWarning(logger, date, forecast.Supports(date));
                }
                if (india.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                    india.TimeOfDay < new TimeSpan(9,15,0) || india.TimeOfDay >= new TimeSpan(15,0,0) ||
                    !ContinuationForecast.Packaged.Supports(date))
                {
                    feed.Track([]);
                    timer.Period = TimeSpan.FromSeconds(30);
                    continue;
                }
                timer.Period = RefreshInterval(feed.Keys.Length);
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var recent = now.AddMinutes(-4);
                var spot = await (from c in db.Candles.AsNoTracking()
                    join i in db.Instruments.AsNoTracking() on c.InstrumentId equals i.Id
                    where i.Exchange == "BSE" && i.Type == InstrumentType.Index && i.TradingSymbol == "SENSEX" &&
                        i.IsActive && c.IntervalSeconds == 60 && c.OpenTimeUtc >= recent && c.OpenTimeUtc < now
                    orderby c.OpenTimeUtc descending select c.Close).FirstOrDefaultAsync(token);
                if (spot <= 0) { feed.Track([]); continue; }
                var centre = decimal.Round(spot / 100m, MidpointRounding.AwayFromZero) * 100m;
                var until = date.AddDays(9);
                var rows = await db.Instruments.AsNoTracking().Where(i => i.IsActive &&
                    i.Exchange == "BSE" && i.Segment == InstrumentSegment.FuturesAndOptions &&
                    i.TradingSymbol.StartsWith("SENSEX") && i.ExpiryDate > date && i.ExpiryDate <= until &&
                    (i.Type == InstrumentType.CallOption || i.Type == InstrumentType.PutOption) &&
                    i.StrikePrice >= centre - 500 && i.StrikePrice <= centre + 500 && i.LotSize > 0)
                    .ToArrayAsync(token);
                var expiry = rows.Min(i => i.ExpiryDate);
                await catalog.PrepareAsync(token);
                // The first download can span a strip move. Re-read both
                // identity and spot rather than subscribing a stale centre.
                if (clock.GetUtcNow() - now >= TimeSpan.FromSeconds(10)) continue;
                var verified = rows.Where(i => i.ExpiryDate == expiry && i.StrikePrice % 100 == 0)
                    .Select(i => (Instrument:i, Key:catalog.CachedOptionKey(i)))
                    .Where(p => p.Key != null)
                    .Select(p => new SensexContinuationFeed.Binding(p.Key!, p.Instrument,
                        (int)p.Instrument.StrikePrice!.Value * (p.Instrument.Type == InstrumentType.CallOption ? 1 : -1)))
                    .GroupBy(b => b.SignedStrike).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
                feed.Track(verified);
                timer.Period = RefreshInterval(verified.Length);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                RefreshFailed(logger, ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(token));
    }

    // Avoid an entire half-minute asleep if the first post-restart query
    // preceded spot delivery or the contract master was temporarily unavailable.
    internal static TimeSpan RefreshInterval(int keys) => TimeSpan.FromSeconds(keys == 0 ? 2 : 30);
}
