using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class WorkspaceValuationWorker(IServiceScopeFactory scopes, TimeProvider clock,
    IOptions<LiveNiftyOptions> options, ILogger<WorkspaceValuationWorker> logger,
    WorkspaceValuationSnapshots? snapshots = null) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken token) => !options.Value.Enabled ? Task.CompletedTask :
        Task.WhenAll(MarketWorkspaceRefreshQueue.Markets.Select(market => RunAsync(market, token)));
    private async Task RunAsync(string market, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
            if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                TimeOnly.FromDateTime(local.DateTime) < new TimeOnly(9, 0) || TimeOnly.FromDateTime(local.DateTime) > new TimeOnly(15, 45)) continue;
            var stopwatch = Stopwatch.StartNew();
            long readMs = 0;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await using var scope = scopes.CreateAsyncScope();
                var value = await scope.ServiceProvider.GetRequiredService<IWorkspaceValuationReader>().GetAsync(market, timeout.Token);
                snapshots?.Store(value);
                readMs = stopwatch.ElapsedMilliseconds;
                await scope.ServiceProvider.GetRequiredService<ILiveMarketDataPublisher>().PublishValuationAsync(value, timeout.Token);
                if (stopwatch.ElapsedMilliseconds >= 1000) Slow(logger, market, readMs, stopwatch.ElapsedMilliseconds - readMs);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { Failed(logger, market, error); }
        } while (await timer.WaitForNextTickAsync(token));
    }
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} display valuation delayed: lifecycle/read {ReadMs} ms, publish {PublishMs} ms.")]
    private static partial void Slow(ILogger logger, string market, long readMs, long publishMs);
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} display valuation unavailable; clients must expire the original quote clocks.")]
    private static partial void Failed(ILogger logger, string market, Exception error);
}
