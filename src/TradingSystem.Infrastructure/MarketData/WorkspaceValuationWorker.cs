using System.Diagnostics;
using System.Threading.Channels;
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
        // A slow publisher must not hold a database scope or stall HTTP valuations.
        // Each message is a complete snapshot, so intermediate display frames can be dropped.
        var pending = Channel.CreateBounded<WorkspaceValuationSnapshot>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
        });
        await Task.WhenAll(RefreshAsync(market, pending.Writer, token), DeliverAsync(market, pending.Reader, token));
    }

    private async Task RefreshAsync(string market, ChannelWriter<WorkspaceValuationSnapshot> pending, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            if (!WorkspaceValuationSnapshots.InRefreshWindow(clock.GetUtcNow())) continue;
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await using var scope = scopes.CreateAsyncScope();
                var value = await scope.ServiceProvider.GetRequiredService<IWorkspaceValuationReader>().GetAsync(market, timeout.Token);
                snapshots?.Store(value);
                pending.TryWrite(value);
                if (stopwatch.ElapsedMilliseconds >= 1000) Slow(logger, market, stopwatch.ElapsedMilliseconds, 0);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { Failed(logger, market, error); }
        } while (await timer.WaitForNextTickAsync(token));
    }
    private async Task DeliverAsync(string market, ChannelReader<WorkspaceValuationSnapshot> pending, CancellationToken token)
    {
        await foreach (var value in pending.ReadAllAsync(token))
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ILiveMarketDataPublisher>().PublishValuationAsync(value, timeout.Token);
                if (stopwatch.ElapsedMilliseconds >= 1000) Slow(logger, market, 0, stopwatch.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { DeliveryFailed(logger, market, error); }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} valuation delivery failed; HTTP refresh is independent.")]
    private static partial void DeliveryFailed(ILogger logger, string market, Exception error);
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} display valuation delayed: lifecycle/read {ReadMs} ms, publish {PublishMs} ms.")]
    private static partial void Slow(ILogger logger, string market, long readMs, long publishMs);
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} display valuation unavailable; clients must expire the original quote clocks.")]
    private static partial void Failed(ILogger logger, string market, Exception error);
}
