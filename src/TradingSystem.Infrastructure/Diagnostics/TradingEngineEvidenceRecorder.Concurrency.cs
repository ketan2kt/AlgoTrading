using System.Collections.Concurrent;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class TradingEngineEvidenceRecorder
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> captureLanes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim captureAdmission = new(1, 1);
    private readonly SemaphoreSlim captureReaderGate = new(1, 1);
    private int captureReaders;

    // Keep exact head/tail/frame ordering within one market/engine, but do not
    // hold every other market behind its durable filesystem write.
    internal async Task<IAsyncDisposable> EnterCaptureLaneAsync(string market, string engine, CancellationToken token)
    {
        var lane = captureLanes.GetOrAdd(market + "/" + engine, _ => new SemaphoreSlim(1, 1));
        await lane.WaitAsync(token);
        try
        {
            var reader = await EnterCaptureReadAsync(token);
            return new CaptureLease(async () =>
            {
                try { await reader.DisposeAsync(); }
                finally { lane.Release(); }
            });
        }
        catch { lane.Release(); throw; }
    }

    private async Task<IAsyncDisposable> EnterCaptureReadAsync(CancellationToken token)
    {
        await captureAdmission.WaitAsync(token);
        try
        {
            await captureReaderGate.WaitAsync(token);
            try
            {
                if (captureReaders == 0) await gate.WaitAsync(token);
                captureReaders++;
            }
            finally { captureReaderGate.Release(); }
        }
        finally { captureAdmission.Release(); }
        return new CaptureLease(async () =>
        {
            await captureReaderGate.WaitAsync(CancellationToken.None);
            try { if (--captureReaders == 0) gate.Release(); }
            finally { captureReaderGate.Release(); }
        });
    }

    // Startup recovery and closing seals still exclude ALL producers. Holding
    // admission first prevents a continuous stream of readers starving a seal.
    internal async Task<IAsyncDisposable> EnterCaptureWriteAsync(CancellationToken token)
    {
        await captureAdmission.WaitAsync(token);
        try { await gate.WaitAsync(token); }
        catch { captureAdmission.Release(); throw; }
        return new CaptureLease(() =>
        {
            gate.Release();
            captureAdmission.Release();
            return ValueTask.CompletedTask;
        });
    }

    private sealed class CaptureLease(Func<ValueTask> release) : IAsyncDisposable
    {
        private int disposed;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0 ? release() : ValueTask.CompletedTask;
    }
}
