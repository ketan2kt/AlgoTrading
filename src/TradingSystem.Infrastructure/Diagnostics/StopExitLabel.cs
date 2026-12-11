using Microsoft.EntityFrameworkCore;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Diagnostics;

// Presentation only: do not infer a trailed stop from P&L, the exit price or a partial fill.
internal static class StopExitLabel
{
    internal const string Trail = "Trail SL";
    internal static bool IsStop(string? reason) => reason is "StopLoss" or "StopLossHit" or "SL hit";

    internal static string? ForPosition(MarketPaperPosition position)
    {
        if (position.ClosedAtUtc is null) return null;
        if (position.Status is "BankNiftyConfirmedTrail" or "TrailingStopHit") return Trail;
        if (!IsStop(position.Status) || position.InitialStopLoss is not > 0m) return null;
        var moved = position.Direction == Direction.Buy
            ? position.StopLoss > position.InitialStopLoss : position.StopLoss < position.InitialStopLoss;
        return moved ? Trail : null;
    }

    // Legacy Nifty buys both CE and PE. Only a strictly higher committed stop,
    // recorded by the time of the exit, qualifies. Same-price size updates do not.
    internal static string? ForNifty(string? reason, DateTimeOffset closed, IEnumerable<StopComparison.Point> points)
    {
        if (!IsStop(reason)) return null;
        decimal? first = null;
        foreach (var p in points.Where(p => p.Type == StopComparison.Kind.Desired && p.At <= closed && p.Price > 0m)
                     .OrderBy(p => p.At))
        {
            first ??= p.Price;
            if (p.Price > first) return Trail;
        }
        return null;
    }

    internal static async Task<Dictionary<Guid, string>> ReadNiftyAsync(TradingDbContext db,
        IEnumerable<PaperTradeResult> results, CancellationToken token)
    {
        var stops = results.Where(r => IsStop(r.ExitReason)).ToArray();
        if (stops.Length == 0) return [];
        var outcomes = stops.SelectMany(r => new[] { $"PaperStopSize:{r.SignalId:N}", $"LiveProtectionDesired:{r.SignalId:N}" }).ToArray();
        var from = stops.Min(r => r.ClosedAtUtc).AddDays(-1);
        var to = stops.Max(r => r.ClosedAtUtc);
        var rows = await db.MarketStrategyAudits.AsNoTracking()
            .Where(a => a.Market == "nifty" && a.CandleTimeUtc >= from && a.CandleTimeUtc <= to && outcomes.Contains(a.Outcome))
            .Select(a => new { a.CandleTimeUtc, a.Outcome, a.ReasonsJson }).ToListAsync(token);
        var byId = rows.SelectMany(a => StopComparison.Parse(a.CandleTimeUtc, a.Outcome, a.ReasonsJson)).ToLookup(p => p.Source);
        return stops.Where(r => ForNifty(r.ExitReason, r.ClosedAtUtc, byId[r.SignalId]) == Trail)
            .ToDictionary(r => r.SignalId, _ => Trail);
    }
}
