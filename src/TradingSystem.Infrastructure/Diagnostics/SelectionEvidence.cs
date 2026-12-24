namespace TradingSystem.Infrastructure.Diagnostics;

// Owned by one evaluation, never shared across minutes. Offload the spool's
// synchronous network file operations too, not just its asynchronous write.
// Both records finish in order before the serial lane can leave this pass.
internal sealed class SelectionEvidence(bool concurrent) : IAsyncDisposable
{
    private Task pending = Task.CompletedTask;

    internal Task WriteAsync(Func<Task> write)
    {
        if (!concurrent) return write();
        var previous = pending;
        pending = Task.Run(async () =>
        {
            await previous;
            await write();
        });
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => new(pending);
}
