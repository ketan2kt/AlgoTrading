namespace TradingSystem.Application.Execution;

public sealed record ReplayUnderlyingInputClock(DateTimeOffset EvaluatedAt, DateTimeOffset? ReceivedAt)
{
    public bool IsFresh(int maximumAgeSeconds) => ReceivedAt is { } received && received <= EvaluatedAt &&
        EvaluatedAt - received <= TimeSpan.FromSeconds(maximumAgeSeconds);
}
