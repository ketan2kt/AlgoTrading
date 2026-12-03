namespace TradingSystem.Application.Execution;

public sealed record ReplayObservedMarketAudit(string Market, int Frames,
    ReplayObservedInputReadResult InputIntegrity);
public sealed record ReplayObservedSessionAudit(DateOnly Date, DateTimeOffset CheckedAtUtc,
    IReadOnlyList<ReplayObservedMarketAudit> Markets);

public interface IReplayObservedInputStore
{
    Task<IReadOnlyList<ReplayInputFrame>> ReadAsync(DateOnly tradingDate, string market, CancellationToken token);
    Task<ReplayObservedSessionAudit> AuditAsync(DateOnly tradingDate, string market, CancellationToken token);
}
