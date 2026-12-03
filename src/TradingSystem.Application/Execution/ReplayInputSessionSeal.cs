namespace TradingSystem.Application.Execution;

public sealed record ReplayInputSessionSeal(DateOnly Date, string Market, string Engine,
    DateTimeOffset SealedAtUtc, IReadOnlyList<ReplayInputReference> Heads);
