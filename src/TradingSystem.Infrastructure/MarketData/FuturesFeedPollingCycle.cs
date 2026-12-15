using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

internal static class FuturesFeedPollingCycle
{
    internal static async Task RunAsync(Func<TradingMarketDefinition, Task> process,
        Action<Exception> failed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { await process(TradingMarketCatalog.Sensex); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) { failed(exception); }
    }
}
