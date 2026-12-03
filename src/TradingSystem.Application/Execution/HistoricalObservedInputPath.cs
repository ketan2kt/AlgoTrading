namespace TradingSystem.Application.Execution;

public sealed record HistoricalObservedInputPathReference(string Id, int Count)
{
    public int Format { get; init; } = 1;
}
public interface IHistoricalObservedInputPath : IReadOnlyList<ReplayInputFrame>
{
    HistoricalObservedInputPathReference Reference { get; }
}
