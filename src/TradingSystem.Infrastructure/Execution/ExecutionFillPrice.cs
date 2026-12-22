using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Broker.Upstox;

namespace TradingSystem.Infrastructure.Execution;

internal static class ExecutionFillPrice
{
    // Only after a positive buy quantity was independently observed. Do not
    // wait for a second endpoint to price it before protecting those units.
    internal static async Task<(decimal? Average, int Quantity)> ReadAsync(
        Func<CancellationToken, Task<(decimal? Average, int Quantity)>> read, CancellationToken token)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            return await read(bounded.Token).WaitAsync(bounded.Token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is
            OperationCanceledException or TimeoutException or
            GrowwApiException { StatusCode: 404 or 408 or >= 500 } or
            UpstoxExecutionException { HttpStatus: 404 or 408 or >= 500 } or
            HttpRequestException { StatusCode: null } and not UpstoxExecutionException)
        {
            return (null, 0);
        }
    }
}
