using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class NiftyDecisionFeed
{
    internal sealed record GrowwRequest(Guid Id, string Symbol, string Key, long Version, DateTimeOffset End);

    // Request the missing leg only if Upstox cannot already deliver the pair.
    internal GrowwRequest? StandbyFutureRequest(DateTimeOffset end)
    {
        var now = clock.GetUtcNow();
        if (routing is not { Source: "Upstox" } || !routing.IsReady("NIFTY", "Groww") ||
            now < end || now >= end.AddSeconds(1) || HasStreamClose(false, end, now)) return null;
        lock (sync)
            if (storedClose == end && storedProvider == "Upstox") return null;
        return For("Groww").MissingFuture(end);
    }

    internal GrowwRequest? MissingFuture(DateTimeOffset end)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (provider != "Groww" || futureKey == null || futureId == Guid.Empty ||
                future is not { IsActive: true, Exchange: "NSE", Type: InstrumentType.Future, GrowwSymbol: { } symbol } ||
                future.Id != futureId || string.IsNullOrWhiteSpace(symbol) ||
                end != NiftyClosedMinuteRefresh.CloseAt(now) || !IndexEntrySession.Regular(end.AddMinutes(-1)) ||
                now - end > SensexMinuteCache.Deadline || Closed(futureBar, futureWindow, now) != null ||
                futureBar?.Start == end.AddMinutes(-1) && futureBar.Conflict) return null;
            return new(futureId, symbol, futureKey, generation, end);
        }
    }

    internal bool SupplyFuture(GrowwRequest request, GrowwHistoricalCandles history)
    {
        if (history is not { Source: "Groww", IntervalInMinutes: 1 }) return false;
        var start = request.End.AddMinutes(-1);
        var match = history.Candles.Where(c =>
            GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp) == start).Distinct().Take(2).ToArray();
        if (match.Length != 1) return false;
        var row = match[0];
        if (row.Volume <= 0 || row.Low <= 0 || row.Low > Math.Min(row.Open, row.Close) ||
            row.High < Math.Max(row.Open, row.Close)) return false;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (provider != "Groww" || request.Version != generation || request.Key != futureKey ||
                request.Id != futureId || request.Symbol != future?.GrowwSymbol ||
                now < request.End || now - request.End > SensexMinuteCache.Deadline ||
                !IndexEntrySession.Regular(start) || request.End != NiftyClosedMinuteRefresh.CloseAt(now)) return false;
            var native = new Bar(start, now, row.Open, row.High, row.Low, row.Close, row.Volume, Confirmed: true);
            if (futureBar?.Start == start && (futureBar with { Published = now }) != native)
            {
                if (!futureBar.Conflict) generation++;
                futureBar = futureBar with { Conflict = true };
                return false;
            }
            futureBar = native;
            CheckReady();
            return true;
        }
    }
}
