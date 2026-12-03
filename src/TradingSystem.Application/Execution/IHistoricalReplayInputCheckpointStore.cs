namespace TradingSystem.Application.Execution;

// Worker-private input checkpoints, not published reports or accepted trades.
public interface IHistoricalReplayInputCheckpointStore
{
    Task<HistoricalReplayArchiveSlice?> ReadAsync(string identity, CancellationToken token);
    Task SaveAsync(string identity, HistoricalReplayArchiveSlice slice, CancellationToken token);
}
