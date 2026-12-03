namespace TradingSystem.Application.Execution;

public sealed record HistoricalObservedInputPathReference(string Id, int Count);
public interface IHistoricalObservedInputPath : IReadOnlyList<ReplayInputFrame>
{
    HistoricalObservedInputPathReference Reference { get; }
}
