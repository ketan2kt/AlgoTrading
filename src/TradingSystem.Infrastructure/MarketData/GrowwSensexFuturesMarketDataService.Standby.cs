using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class GrowwSensexFuturesMarketDataService
{
    private sealed record StandbyVolume(string Provider, string Outcome, int ElapsedMs, int Reads);

    // The standby cash feed is already running. When the current provider
    // lacks the minute, check the exact same future without changing the route.
    // Never race the foreground worker for its provider or share a DbContext.
    private async Task<StandbyVolume?> ReadSensexStandbyAsync(DateTimeOffset end, CancellationToken stopping)
    {
        if (nifty == null || gateway is not PaperMarketDataGateway paper ||
            minuteReader?.Enabled != true || minutes?.TrackedFuture(end) is not { } future) return null;
        var active = PaperDataSource.Of(gateway, "sensex");
        var other = active == "Groww" ? "Upstox" : "Groww";
        var reads = 0;
        StandbyVolume Result(string outcome) =>
            new(other, outcome, (int)(timeProvider.GetUtcNow() - end).TotalMilliseconds, reads);
        bool Needed() => timeProvider.GetUtcNow() < end.AddSeconds(4) &&
            minutes.TrackedFuture(end)?.Id == future.Id && PaperDataSource.Of(gateway, "sensex") == active &&
            !nifty.HasSensexFuture(active, future.Id, end) && !nifty.HasSensexFuture(other, future.Id, end);
        if (!Needed()) return null;
        try
        {
            var start = end.ToOffset(TimeSpan.FromMinutes(330));
            var open = new DateTimeOffset(start.Date.AddHours(9).AddMinutes(15), start.Offset).ToUniversalTime();
            StandbyVolume? last = null;
            foreach (var ms in new[] { 450, 2350 })
            {
                var wait = end.AddMilliseconds(ms) - timeProvider.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, timeProvider, stopping);
                if (!Needed()) return last;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(900));
                reads++;
                var rows = await paper.ReadFreshNativeHistoryAsync(other, new("BSE", "FNO",
                    future.GrowwSymbol!, open, end, "1minute"), deadline.Token);
                var state = CheckSensexStandby(rows, other, end);
                last = Result(state);
                if (state == "BarAbsent") continue;
                if (state != "Confirmed" || !Needed()) return last;
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<GrowwHistoricalCandleImporter>()
                    .ImportAsync(future, NiftyClosedMinuteRefresh.PublishedFutures(rows),
                        timeProvider.GetUtcNow(), deadline.Token, open, end);
                if (!Needed()) return Result("Superseded");
                nifty.SensexFutureStored(other, future.Id, end);
                return Result("Stored");
            }
            return last;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return null; }
        catch (Exception e)
        {
            return Result(e is OperationCanceledException or TimeoutException ? "Timeout" : "ReadOrImportFailed");
        }
    }

    internal static string CheckSensexStandby(GrowwHistoricalCandles rows, string provider, DateTimeOffset end)
    {
        if (rows.Source != provider || rows.IntervalInMinutes != 1) return "WrongSourceOrInterval";
        var expected = end.AddMinutes(-1);
        var byMinute = rows.Candles.Select(c => (Bar: c,
            Start: GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp))).ToArray();
        var current = byMinute.Where(r => r.Start == expected).Select(r => r.Bar).Distinct().ToArray();
        if (current.Length == 0) return "BarAbsent";
        if (current.Length != 1) return "ConflictingBars";
        if (current[0].Volume <= 0) return "NoPositiveVolume";
        return byMinute.Any(r => r.Start < expected && r.Bar.Volume > 0) ? "Confirmed" : "MissingBaseline";
    }
}
