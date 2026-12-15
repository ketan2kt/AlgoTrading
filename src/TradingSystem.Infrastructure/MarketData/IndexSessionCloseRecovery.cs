using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

// The last minute is not final while the quote workers are running. Recover it from
// each native history independently, without extending trading or changing routing.
internal sealed partial class IndexSessionCloseRecovery(IServiceScopeFactory scopes,
    IGrowwReadOnlyGateway groww, UpstoxPaperDataClient upstox, MarketWorkspaceRefreshQueue refresh,
    IOptions<LiveNiftyOptions> options, TimeProvider clock, ILogger<IndexSessionCloseRecovery> logger)
    : BackgroundService
{
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);
    private static readonly TimeOnly[] Checks = [new(8, 45), new(8, 55), new(15, 30, 15), new(15, 31, 15),
        new(15, 35), new(15, 45), new(16, 0), new(18, 0)];

    internal static DateTimeOffset NextCheck(DateTimeOffset now)
    {
        var local = now.ToOffset(India);
        var day = DateOnly.FromDateTime(local.Date);
        foreach (var time in Checks)
        {
            var next = new DateTimeOffset(day.ToDateTime(time), India);
            if (next > now) return next;
        }
        return new DateTimeOffset(day.AddDays(1).ToDateTime(Checks[0]), India);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            await RecoverAsync(stoppingToken);
            var now = clock.GetUtcNow();
            await Task.Delay(NextCheck(now) - now, clock, stoppingToken);
        }
    }

    internal async Task RecoverAsync(CancellationToken token)
    {
        foreach (var code in MarketWorkspaceRefreshQueue.Markets)
        {
            var market = TradingMarketCatalog.Get(code);
            await AttemptAsync(market, "Groww", token);
            if (upstox.Enabled) await AttemptAsync(market, "Upstox", token);
        }
    }

    private async Task AttemptAsync(TradingMarketDefinition market, string source, CancellationToken token)
    {
        try
        {
            var now = clock.GetUtcNow();
            var local = now.ToOffset(India);
            var today = DateOnly.FromDateTime(local.Date);
            var end = new DateTimeOffset(today.ToDateTime(market.SessionEnd), India).ToUniversalTime();
            // No startup work during the active feed window. Never request a forming bar.
            if (local.TimeOfDay >= TimeSpan.FromHours(9) && now < end.AddSeconds(15)) return;
            if (now < end) end = end.AddDays(-1);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var instrument = await db.Instruments.AsNoTracking().SingleOrDefaultAsync(i =>
                i.IsActive && i.Exchange == market.Exchange && i.Type == InstrumentType.Index &&
                i.TradingSymbol == market.UnderlyingSymbol, deadline.Token);
            if (instrument?.GrowwSymbol is null) return;

            // Use a real near-close session for this feed, including across holidays and restarts.
            var anchor = end.AddMinutes(-15).TimeOfDay;
            var closeTime = end.TimeOfDay;
            var candles = db.Candles.AsNoTracking().Where(c => c.InstrumentId == instrument.Id &&
                c.IntervalSeconds == 60 && c.Source == source && c.IsValid);
            var prior = await candles.Where(c => c.OpenTimeUtc >= end.AddDays(-10) && c.OpenTimeUtc < end &&
                    c.OpenTimeUtc.UtcDateTime.TimeOfDay >= anchor && c.OpenTimeUtc.UtcDateTime.TimeOfDay < closeTime)
                .MaxAsync(c => (DateTimeOffset?)c.OpenTimeUtc, deadline.Token);
            if (prior is null) return;
            var last = new DateTimeOffset(prior.Value.UtcDateTime.Date.Add(closeTime)).AddMinutes(-1);
            if (prior.Value == last) return;
            if (await candles.AnyAsync(c => c.OpenTimeUtc == last, deadline.Token)) return;

            if (source == "Groww")
            {
                var vault = scope.ServiceProvider.GetRequiredService<IGrowwTokenVault>();
                if (string.IsNullOrWhiteSpace(await vault.GetValidTokenAsync(deadline.Token)))
                    throw new InvalidOperationException("No current Groww session.");
            }
            var request = new GrowwHistoricalCandleRequest(market.Exchange, market.QuoteSegment,
                instrument.GrowwSymbol, last.AddMinutes(-1), last.AddMinutes(1), "1minute");
            var history = source == "Groww"
                ? await groww.GetHistoricalCandlesAsync(request, deadline.Token)
                : await upstox.GetHistoryAsync(request, deadline.Token, refreshClose: true);
            if (history.Source != source || history.IntervalInMinutes != 1 ||
                !history.Candles.Any(c => GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp) == last))
                throw new InvalidDataException("Native closing minute not available.");
            var count = await new GrowwHistoricalCandleImporter(db).ImportAsync(instrument,
                history, now, deadline.Token, last, last.AddMinutes(1));
            if (count == 0) return;
            refresh.Request(market.Code);
            Recovered(logger, market.Code, source, last);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { Missing(logger, market.Code, source, ex.GetType().Name); }
    }

    [LoggerMessage(1710, LogLevel.Information, "Recovered {Market} {Provider} closing minute {Stamp}.")]
    private static partial void Recovered(ILogger logger, string market, string provider, DateTimeOffset stamp);

    [LoggerMessage(1711, LogLevel.Warning, "Closing minute recovery pending: {Market} {Provider} ({Reason}).")]
    private static partial void Missing(ILogger logger, string market, string provider, string reason);
}
