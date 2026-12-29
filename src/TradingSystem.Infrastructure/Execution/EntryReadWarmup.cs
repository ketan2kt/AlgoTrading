using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// One optional pass, independent of the order and protection loops. In particular
// a slow database must not add a startup barrier or cause a retry storm.
internal sealed partial class EntryReadWarmup(IServiceScopeFactory scopes, ILogger<EntryReadWarmup> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            await EfPaperLifecycleAuditStore.PrimeReadsAsync(db, budget.Token);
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
