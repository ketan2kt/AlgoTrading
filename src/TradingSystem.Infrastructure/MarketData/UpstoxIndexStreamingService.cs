using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TradingSystem.Infrastructure.MarketData;

internal interface IWorkspaceIndexStreamOwner
{
    Task RunAsync(Func<CancellationToken, Task> work, CancellationToken token);
}
internal sealed class WorkspaceIndexStreamOwner(LivePriceStreamLease storage) : IWorkspaceIndexStreamOwner
{
    public Task RunAsync(Func<CancellationToken, Task> work, CancellationToken token) => storage.RunDisplayStreamOwnerAsync(work, token);
}

// One server-side, read-only connection for two index prices, not one socket
// per browser. Separate lease/lifetime from capture, orders and strategy feeds.
internal sealed partial class UpstoxIndexStreamingService(IUpstoxIndexStreamTransport transport,
    IWorkspaceIndexStreamOwner owner, IConfiguration configuration, IOptions<LiveNiftyOptions> options,
    WorkspaceIndexQuoteCache quotes, TimeProvider clock, ILogger<UpstoxIndexStreamingService> logger,
    GrowwDecisionStream? primary = null) : BackgroundService
{
    internal static bool Enabled(IConfiguration configuration, LiveNiftyOptions options) => options.Enabled &&
        !ReplayRecorderHosting.IsRecorder(configuration) && configuration["ReplayBackup:Host"] == "Website" &&
        !string.IsNullOrWhiteSpace(configuration["ReplayBackup:UpstoxAnalyticsToken"]);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled(configuration, options.Value)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
            if (local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
                local.TimeOfDay >= new TimeSpan(9, 15, 0) && local.TimeOfDay < new TimeSpan(15, 30, 0))
            {
                var remaining = new DateTimeOffset(local.Date.AddHours(15.5), local.Offset) - clock.GetUtcNow();
                using var end = new CancellationTokenSource(remaining, clock);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, end.Token);
                try
                {
                    await owner.RunAsync(RunStreamsAsync, session.Token);
                }
                catch (OperationCanceledException) when (session.IsCancellationRequested) { }
                catch (Exception error) { Failed(logger, error.GetType().Name, 30); }
            }
            await Task.Delay(TimeSpan.FromSeconds(30), clock, stoppingToken);
        }
    }
    // Both feeds share the website ownership lease, not a socket or retry loop.
    private Task RunStreamsAsync(CancellationToken token) =>
        primary == null ? RunOwnedAsync(token) : Task.WhenAll(RunOwnedAsync(token), primary.RunAsync(token));

    internal async Task RunOwnedAsync(CancellationToken token)
    {
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var started = clock.GetUtcNow(); TimeSpan delay;
            try
            {
                await transport.ConsumeAsync(configuration["ReplayBackup:UpstoxAnalyticsToken"]!, quote =>
                    quotes.Observe(quote.Market, quote.Price, quote.Provider, quote.SourceAtUtc, quote.ReceivedAtUtc), token);
                delay = RetryDelay(++failures);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (clock.GetUtcNow() - started >= TimeSpan.FromMinutes(1)) failures = 0;
                delay = error is IndexStreamRetryException retry ? retry.Delay : RetryDelay(++failures);
                // Never log exception text/inner exceptions: socket URIs contain
                // one-use credentials. Polling remains independent and running.
                Failed(logger, error.GetType().Name, delay.TotalSeconds);
            }
            if (token.IsCancellationRequested) return;
            await Task.Delay(delay, clock, token);
        }
    }
    internal static TimeSpan RetryDelay(int failures) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Clamp(failures, 1, 6) - 1)));
    [LoggerMessage(Level = LogLevel.Warning, Message = "Index display stream unavailable ({FailureType}); retry in {DelaySeconds}s. Polling and capture are unchanged.")]
    private static partial void Failed(ILogger logger, string failureType, double delaySeconds);
}
