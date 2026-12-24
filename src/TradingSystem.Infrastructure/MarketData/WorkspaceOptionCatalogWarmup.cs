using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TradingSystem.Infrastructure.MarketData;

// Reuses the paper provider's dated public catalog. It does not open a feed,
// touch broker orders or block valuation queries while metadata is loading.
internal sealed partial class WorkspaceOptionCatalogWarmup(UpstoxPaperDataClient client, IConfiguration config,
    IOptions<LiveNiftyOptions> options, TimeProvider clock, ILogger<WorkspaceOptionCatalogWarmup> logger,
    WorkspacePremiumDisplay? premiums = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        if (!UpstoxIndexStreamingService.Enabled(config, options.Value)) return;
        while (!token.IsCancellationRequested)
        {
            var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
            if (local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
                local.TimeOfDay >= new TimeSpan(9, 0, 0) && local.TimeOfDay < new TimeSpan(15, 30, 0))
            {
                try
                {
                    await client.PrepareAsync(token);
                    if (premiums != null) await premiums.RefreshAsync(client, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) { Failed(logger, error.GetType().Name); }
            }
            await Task.Delay(TimeSpan.FromSeconds(30), clock, token);
        }
    }
    [LoggerMessage(Level = LogLevel.Warning, Message = "Display option catalog unavailable ({FailureType}); existing quote fallback remains active.")]
    private static partial void Failed(ILogger logger, string failureType);
}
