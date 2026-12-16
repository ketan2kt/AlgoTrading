using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

internal static class FuturesFeedPollingCycle
{
    // Bound the primary quote request and its backup attempt together.
    internal static readonly TimeSpan QuoteTimeout = TimeSpan.FromSeconds(12);

    internal static async Task RunAsync(Func<TradingMarketDefinition, Task> process,
        Action<Exception> failed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { await process(TradingMarketCatalog.Sensex); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) { failed(exception); }
    }
}
