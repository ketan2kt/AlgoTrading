using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class GrowwSensexFuturesMarketDataService
{
    private sealed record StandbyVolume(string Provider, string Outcome, int ElapsedMs, int Reads,
        string? Supplement);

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
        string? supplement = null;
        StandbyVolume Result(string outcome) =>
            new(other, outcome, (int)(timeProvider.GetUtcNow() - end).TotalMilliseconds, reads, supplement);
        bool Needed() => timeProvider.GetUtcNow() < end.AddSeconds(4) &&
            minutes.TrackedFuture(end)?.Id == future.Id && PaperDataSource.Of(gateway, "sensex") == active &&
            !nifty.HasSensexFuture(active, future.Id, end) && !nifty.HasSensexFuture(other, future.Id, end);
        if (!Needed()) return null;
        try
        {
            var start = end.ToOffset(TimeSpan.FromMinutes(330));
            var open = new DateTimeOffset(start.Date.AddHours(9).AddMinutes(15), start.Offset).ToUniversalTime();
            StandbyVolume? last = null;
            // Allow a slow history response time to complete inside the first
            // second. Keep the later correction and the same two-read ceiling.
            foreach (var ms in new[] { other == "Groww" ? 180 : 280, 2350 })
            {
                var wait = end.AddMilliseconds(ms) - timeProvider.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, timeProvider, stopping);
                if (!Needed()) return last;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(900));
                reads++;
                var rows = await ReadStandbyHistoryAsync(ct => paper.ReadFreshNativeHistoryAsync(other,
                    new("BSE", "FNO", future.GrowwSymbol!, open, end, "1minute"), ct),
                    reads, stopping, deadline.Token);
                if (rows is null)
                {
                    last = Result("TransientReadFailure");
                    continue;
                }
                volumeReview.Observe(future.Id, other, end, rows, future.TradingSymbol);
                var state = CheckSensexStandby(rows, other, end);
                if (state == "BarAbsent" && other == "Upstox" && Needed())
                {
                    (rows, var proof) = await SupplementStandbyAsync(rows, minutes, future.TradingSymbol,
                        end, timeProvider, reads == 1, ct => minuteReader.ReadSensexFutureCloseAsync(future, end, ct),
                        deadline.Token, Needed);
                    supplement = proof ?? supplement;
                    state = CheckSensexStandby(rows, other, end);
                }
                last = Result(state);
                if (state is "BarAbsent" or "NoPositiveVolume") continue;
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

    // A transient failure of read one must not cancel the already budgeted
    // second window. Never retry a write, shutdown, quota or credential error.
    internal static async Task<GrowwHistoricalCandles?> ReadStandbyHistoryAsync(
        Func<CancellationToken, Task<GrowwHistoricalCandles>> read, int attempt,
        CancellationToken stopping, CancellationToken deadline)
    {
        try
        {
            var rows = await read(deadline);
            deadline.ThrowIfCancellationRequested();
            return rows;
        }
        catch (Exception error) when (attempt == 1 && !stopping.IsCancellationRequested &&
            error is TimeoutException or OperationCanceledException or
                HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.RequestTimeout or
                    System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or
                    System.Net.HttpStatusCode.GatewayTimeout } or GrowwApiException { StatusCode: 408 or 502 or 503 or 504 })
        {
            return null;
        }
    }

    // A standby history miss has the same native proof options as the primary.
    // Never replace a published bar or mix providers. Keep the second history
    // attempt available even when the optional quote fails.
    internal static async Task<(GrowwHistoricalCandles Rows, string? Proof)> SupplementStandbyAsync(
        GrowwHistoricalCandles rows, SensexMinuteCache cache, string symbol, DateTimeOffset end,
        TimeProvider clock, bool first, Func<CancellationToken, Task<GrowwHistoricalCandle?>> read,
        CancellationToken token, Func<bool>? stillNeeded = null)
    {
        var expected = end.AddMinutes(-1);
        if (CheckSensexStandby(rows, "Upstox", end) != "BarAbsent" ||
            !rows.Candles.Any(c => c.Volume > 0 &&
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp) < expected))
            return (rows, null);
        var streamed = cache.SupplyMissingFuture(symbol, expected, rows);
        if (!ReferenceEquals(streamed, rows)) return (streamed, "Stream");
        var now = clock.GetUtcNow();
        if (!first || now < end || now >= end.AddMilliseconds(750)) return (rows, null);
        // On a quick history miss the single prev_ohlc read used to observe
        // the very same publication gap. Give the exchange a second window
        // while still leaving up to 175 ms for the quote and time to commit.
        // A native stream correction can complete the proof without HTTP.
        var spacing = end.AddMilliseconds(560) - now;
        if (spacing > TimeSpan.Zero)
        {
            await Task.Delay(spacing, clock, token);
            if (stillNeeded?.Invoke() == false || clock.GetUtcNow() >= end.AddMilliseconds(750))
                return (rows, null);
            streamed = cache.SupplyMissingFuture(symbol, expected, rows);
            if (!ReferenceEquals(streamed, rows)) return (streamed, "Stream");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(175));
        try
        {
            var bar = await read(deadline.Token);
            if (!deadline.IsCancellationRequested && clock.GetUtcNow() < end.AddSeconds(1) &&
                bar is { Volume: > 0 } && GrowwHistoricalCandleImporter.ParseIndiaTimestamp(bar.SourceTimestamp) == expected)
                return (rows with { Candles = [.. rows.Candles, bar], ClosingPrice = bar.Close }, "ClosedQuote");
        }
        catch (Exception error) when (!token.IsCancellationRequested && Execution.NiftyOptionWindow.Recoverable(error))
        {
            return (rows, "QuoteUnavailable");
        }
        return (rows, "NoClosedQuote");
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
