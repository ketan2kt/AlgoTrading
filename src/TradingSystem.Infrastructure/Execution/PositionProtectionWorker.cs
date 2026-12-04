using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TradingSystem.Infrastructure.Execution;

// A slow analysis/telemetry cycle cannot own the only stop observer. Each market
// gets its own bounded lane; no entries, new targets or partials originate here.
internal sealed partial class PositionProtectionWorker(AutomatedPaperTradingService nifty,
    MultiMarketPaperTradingService markets, IOptions<AutomatedPaperTradingOptions> options,
    TimeProvider clock, ILogger<PositionProtectionWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => !options.Value.Enabled ? Task.CompletedTask :
        Task.WhenAll(RunAsync("nifty", nifty.ProtectCommittedStopsAsync, stoppingToken),
            RunAsync("sensex", token => markets.ProtectCommittedStopsAsync("sensex", token), stoppingToken),
            RunAsync("bank-nifty", token => markets.ProtectCommittedStopsAsync("bank-nifty", token), stoppingToken));

    private async Task RunAsync(string market, Func<CancellationToken, Task<bool>> protect, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (!token.IsCancellationRequested)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            try { await protect(linked.Token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception exception) { ProtectionDelayed(logger, market, exception); }
            if (!await timer.WaitForNextTickAsync(token)) return;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fast position protection for {Market} was delayed or unavailable; existing full management remains active.")]
    private static partial void ProtectionDelayed(ILogger logger, string market, Exception exception);
}
