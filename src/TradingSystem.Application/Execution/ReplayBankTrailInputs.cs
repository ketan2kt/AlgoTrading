using TradingSystem.Application.Strategies;

namespace TradingSystem.Application.Execution;

// Raw observations only. Persisted floors, realised P&L and recorded decisions
// are deliberately absent; each replay arm derives its own position state.
public sealed record ReplayBankTrailInputs(string Symbol, DateTimeOffset ObservedAt,
    BankNiftyTrailBook? Book, bool StructureRead, IReadOnlyList<StrategyPriceBar> StructureBars,
    bool SpotRead, BankNiftyTrailSpot? EntrySpot, BankNiftyTrailSpot? CurrentSpot,
    IReadOnlyList<StrategyPriceBar> SpotBars)
{
    public int IntervalSeconds { get; init; } = 60;
}
