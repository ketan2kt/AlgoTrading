using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// One optional pass, independent of the order and protection loops. In particular
// a slow database must not add a startup barrier or cause a retry storm.
internal sealed partial class EntryReadWarmup(IServiceScopeFactory scopes, ILogger<EntryReadWarmup> logger)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(WarmReadsAsync(stoppingToken), Task.Run(() =>
        {
            try { NiftyForecastPolicy.WarmModel(); }
            catch (Exception e) { LogSkipped(logger, e.GetType().Name); }
        }, stoppingToken));

    // Compile the exact first-cycle reads before the bulk history lookups.
    // Discard all values; each entry still rereads controls and lot settings.
    internal static async Task PrimeFirstCycleAsync(TradingDbContext db, CancellationToken token)
    {
        await AutomatedPaperTradingService.PrimeCycleReadAsync(db, token);
        _ = await MultiMarketPaperTradingService.FindUnderlyingAsync(db, TradingMarketCatalog.Sensex,
            DateOnly.MinValue, token);
        _ = await new EfTradingLotConfigurationService(db, TimeProvider.System).GetAsync(token);
    }

    private async Task WarmReadsAsync(CancellationToken stoppingToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        // Non-blocking, one-shot work. A cold EF model can itself occupy the
        // old four-second budget. Never cancel the real entry worker.
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            await PrimeFirstCycleAsync(db, budget.Token);
            await IndexCloseReads.PrimeAsync(db, budget.Token);
            await EfPaperLifecycleAuditStore.PrimeReadsAsync(db, budget.Token);
            await GrowwHistoricalCandleImporter.PrimeCloseReadAsync(db, budget.Token);
            await NiftyDecisionReads.PrimeAsync(db, budget.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            LogSkipped(logger, e.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 3170, Level = LogLevel.Warning,
        Message = "Entry read warmup unavailable ({Reason}); entry checks will run on demand.")]
    private static partial void LogSkipped(ILogger logger, string reason);
}
