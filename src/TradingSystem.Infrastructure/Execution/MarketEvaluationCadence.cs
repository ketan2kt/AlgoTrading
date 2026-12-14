namespace TradingSystem.Infrastructure.Execution;

// One awaited cycle per lane. Slow work coalesces timer ticks rather than
// queuing catch-up evaluations, and never adds a second full interval afterward.
internal static class MarketEvaluationCadence
{
    // An already evaluated bar opens at t, closes at t+interval and the next
    // completed bar cannot exist until t+2*interval. Never defer a cleared retry.
    internal static bool AwaitNextClose(DateTimeOffset? lastOpen, int intervalSeconds, DateTimeOffset now)
        => intervalSeconds > 0 && lastOpen is { } at &&
           now >= at.AddSeconds(intervalSeconds) && now < at.AddSeconds(2d * intervalSeconds);

    internal static async Task RunAsync(TimeProvider clock, TimeSpan interval,
        Func<CancellationToken, Task> cycle, CancellationToken token)
    {
        using var timer = new PeriodicTimer(interval, clock);
        while (!token.IsCancellationRequested)
        {
            await cycle(token);
            if (!await timer.WaitForNextTickAsync(token)) return;
        }
    }
}
