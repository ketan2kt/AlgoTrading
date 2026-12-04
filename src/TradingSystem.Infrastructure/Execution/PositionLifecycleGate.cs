using System.Collections.Concurrent;

namespace TradingSystem.Infrastructure.Execution;

// Serialize paper broker lifecycle transitions, not candle/entry research.
// Broker idempotency and persisted position concurrency remain authoritative.
internal sealed class PositionLifecycleGate : IDisposable
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();
    public async Task<IDisposable> EnterAsync(Guid id, CancellationToken token)
    {
        var gate = gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        return new Lease(gate);
    }
    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private bool disposed;
        public void Dispose() { if (!disposed) { disposed = true; gate.Release(); } }
    }
    public void Dispose() { foreach (var gate in gates.Values) gate.Dispose(); }
}
