using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

// Reuse a healthy worker's pulses. If they stop, allow one independent lightweight
// read per market, not one per tab. Never renew a price's source or receipt clocks.
internal sealed partial class WorkspaceValuationSnapshots(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<WorkspaceValuationSnapshots>? logger = null) : IWorkspaceValuationSnapshots
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromMilliseconds(1250);
    private readonly ConcurrentDictionary<string, WorkspaceValuationSnapshot> latest = new();
    private readonly Dictionary<string, SemaphoreSlim> gates = MarketWorkspaceRefreshQueue.Markets.ToDictionary(m => m, _ => new SemaphoreSlim(1));
    private readonly ConcurrentDictionary<string, DateTimeOffset> retryAfter = new();
    internal void Store(WorkspaceValuationSnapshot value) => latest.AddOrUpdate(value.Market, value,
        (_, old) => value.ReadAtUtc > old.ReadAtUtc ||
            value.ReadAtUtc == old.ReadAtUtc && value.ObservedAtUtc > old.ObservedAtUtc ? value : old);

    internal static bool InRefreshWindow(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(5.5));
        var time = TimeOnly.FromDateTime(local.DateTime);
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            time >= new TimeOnly(9, 0) && time <= new TimeOnly(15, 45);
    }

    private bool CanReuse(WorkspaceValuationSnapshot snapshot)
    {
        var now = clock.GetUtcNow();
        var age = now - snapshot.ObservedAtUtc;
        if (!InRefreshWindow(now)) return true;
        if (age < TimeSpan.Zero || age >= RefreshAfter) return false;
        // A healthy lifecycle timestamp can hide a silent option stream.
        return !snapshot.Positions.Any(p => !p.ClosedAtUtc.HasValue &&
            (p.Quote.Status != "Fresh" || p.Quote.ReceivedAtUtc is not { } receipt ||
                now - receipt >= TimeSpan.FromSeconds(2)));
    }

    public async Task<WorkspaceValuationSnapshot> GetAsync(string market, CancellationToken token)
    {
        if (!gates.TryGetValue(market, out var gate)) throw new ArgumentOutOfRangeException(nameof(market));
        if (latest.TryGetValue(market, out var value) && CanReuse(value)) return value;
        await gate.WaitAsync(token);
        try
        {
            if (latest.TryGetValue(market, out value) && (CanReuse(value) || clock.GetUtcNow() < retryAfter.GetValueOrDefault(market)))
                return value;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await using var scope = scopes.CreateAsyncScope();
            value = await scope.ServiceProvider.GetRequiredService<IWorkspaceValuationReader>().GetAsync(market, timeout.Token);
            Store(value);
            // Even if a provider is silent, allow at most one extra read per second per market.
            retryAfter[market] = clock.GetUtcNow().AddSeconds(1);
            return latest[market];
        }
        catch (Exception error) when (!token.IsCancellationRequested && latest.ContainsKey(market))
        {
            // Preserve the last lifecycle and original timestamps, not a synthetic fresh mark.
            if (logger is not null) RefreshFailed(logger, market, error);
            retryAfter[market] = clock.GetUtcNow().AddSeconds(1);
            return latest[market];
        }
        finally { gate.Release(); }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Market} HTTP valuation refresh failed; retaining original timestamps.")]
    private static partial void RefreshFailed(ILogger logger, string market, Exception error);
}
