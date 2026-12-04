namespace TradingSystem.Infrastructure.Execution;

// One awaited cycle per lane. Slow work coalesces timer ticks rather than
// queuing catch-up evaluations, and never adds a second full interval afterward.
internal static class MarketEvaluationCadence
{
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
