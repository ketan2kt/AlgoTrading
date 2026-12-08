using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

// HTTP fallback shares worker output, including ORIGINAL clocks. A stalled worker
// remains visibly stale; HTTP requests must never make old quotes look new.
internal sealed class WorkspaceValuationSnapshots(IServiceScopeFactory scopes) : IWorkspaceValuationSnapshots
{
    private readonly ConcurrentDictionary<string, WorkspaceValuationSnapshot> latest = new();
    private readonly Dictionary<string, SemaphoreSlim> gates = MarketWorkspaceRefreshQueue.Markets.ToDictionary(m => m, _ => new SemaphoreSlim(1));
    internal void Store(WorkspaceValuationSnapshot value) => latest.AddOrUpdate(value.Market, value,
        (_, old) => value.ReadAtUtc >= old.ReadAtUtc ? value : old);
    public async Task<WorkspaceValuationSnapshot> GetAsync(string market, CancellationToken token)
    {
        if (!gates.TryGetValue(market, out var gate)) throw new ArgumentOutOfRangeException(nameof(market));
        if (latest.TryGetValue(market, out var value)) return value;
        await gate.WaitAsync(token);
        try
        {
            if (latest.TryGetValue(market, out value)) return value;
            await using var scope = scopes.CreateAsyncScope();
            value = await scope.ServiceProvider.GetRequiredService<IWorkspaceValuationReader>().GetAsync(market, token);
            Store(value);
            return latest[market];
        }
        finally { gate.Release(); }
    }
}
