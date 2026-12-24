using TradingSystem.Application.Execution.SensexContinuation;

namespace TradingSystem.Infrastructure.MarketData;

internal interface ISensexVolumeCheck
{
    Task<Dictionary<string, SensexContinuationFeed.TradeStamp>> ReadStampsAsync(
        SensexContinuationFeed.Binding[] contracts, DateTimeOffset end, CancellationToken token);
}

internal interface ISensexUnrolledCheck
{
    Task<Dictionary<string, Premium>> ReadUnrolledAsync(SensexContinuationFeed.Binding[] contracts,
        DateTimeOffset end, IReadOnlyDictionary<string, SensexContinuationFeed.TradeStamp> first, CancellationToken token);
}

internal sealed partial class SensexContinuationFeed
{
    internal readonly record struct TradeStamp(long Epoch, decimal Price, long Total);
    private sealed record LastMinute(DateTimeOffset Start, Premium Candle, TradeStamp Stamp);
    private DateTimeOffset verifiedEnd;
    private int verified, verifiedReads;
    private string? proofStatus;
    private bool proofBusy;

    // Retain the broker I1, never reconstruct OHLC from sampled LTPs. A timer
    // or a book refresh alone cannot make a forming row eligible for scoring.
    private void SaveTail(Series series, DateTimeOffset start, DateTimeOffset published, Premium bar,
        TradeStamp? stamp)
    {
        if (series.Tail is { } old && old.Start > start) return;
        var prior = series.Tail;
        series.Tail = null;
        if (stamp is not { } trade || trade.Epoch < start.ToUnixTimeMilliseconds() ||
            trade.Epoch > published.ToUnixTimeMilliseconds() || trade.Price != bar.Close ||
            trade.Total < bar.Volume || bar.Volume <= 0 || !decimal.IsInteger(bar.Volume)) return;
        // In a full frame, the day volume increase since the last I1 must
        // be explained entirely by the new I1. Any discrepancy waits for
        // the explicit prior-minute final. A native final always wins.
        if (prior != null && prior.Start.AddMinutes(1) == start &&
            trade.Total - prior.Stamp.Total == bar.Volume &&
            !series.Bars.ContainsKey(prior.Start) && series.LatestTrade < start &&
            series.LatestTrade.ToUnixTimeMilliseconds() <= prior.Stamp.Epoch)
        {
            ConfirmTail(series, prior, start);
        }
        series.Tail = new(start, bar, trade);
    }

    private void ConfirmTail(Series series, LastMinute tail, DateTimeOffset end)
    {
        if (verifiedEnd > end || series.Bars.ContainsKey(tail.Start)) return;
        BeginProof(end);
        Bar(series.Contract.Key, tail.Start, end, tail.Candle);
        verified++;
    }

    private void BeginProof(DateTimeOffset end)
    {
        if (end == verifiedEnd) return;
        verifiedEnd = end;
        verified = verifiedReads = 0;
        proofStatus = null;
        proofBusy = false;
    }

    internal void CheckQuietStrikes(DateTimeOffset end, CancellationToken token)
    {
        if (snapshots is not ISensexVolumeCheck reader || token.IsCancellationRequested) return;
        Binding[] keys;
        long version;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (end < verifiedEnd || now < end || now >= end.AddSeconds(1)) return;
            BeginProof(end);
            if (proofBusy || verifiedReads != 0) return;
            var start = end.AddMinutes(-1);
            keys = contracts.Values.Where(s => (reader is ISensexUnrolledCheck || s.Tail?.Start == start) &&
                    !s.Bars.ContainsKey(start))
                .Select(s => s.Contract).ToArray();
            if (keys.Length == 0) return;
            version = generation;
            proofBusy = true;
            verifiedReads++;
        }
        _ = ConfirmQuietAsync(reader, keys, version, end, token);
    }

    private async Task ConfirmQuietAsync(ISensexVolumeCheck reader, Binding[] keys, long version,
        DateTimeOffset end, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(850));
            var rows = await reader.ReadStampsAsync(keys, end, timeout.Token).WaitAsync(timeout.Token);
            lock (sync)
            {
                var now = clock.GetUtcNow();
                if (timeout.IsCancellationRequested || now < end || now >= end.AddSeconds(1) ||
                    end != verifiedEnd || generation != version) return;
                proofStatus = rows.Count == 0 ? "NoFreshStamp" : "Checked";
                foreach (var b in keys)
                {
                    if (!contracts.TryGetValue(b.Key, out var series) || !ReferenceEquals(b, series.Contract) ||
                        series.Tail is not { } tail || tail.Start.AddMinutes(1) != end ||
                        !rows.TryGetValue(b.Key, out var trade) || trade != tail.Stamp ||
                        series.LatestTrade.ToUnixTimeMilliseconds() > trade.Epoch) continue;
                    ConfirmTail(series, tail, end);
                }
                keys = keys.Where(b => rows.ContainsKey(b.Key) && contracts.TryGetValue(b.Key, out var s) &&
                    ReferenceEquals(b, s.Contract) && !s.Bars.ContainsKey(end.AddMinutes(-1))).ToArray();
            }
            if (keys.Length == 0 || reader is not ISensexUnrolledCheck verifier) return;
            var candles = await verifier.ReadUnrolledAsync(keys, end, rows, timeout.Token).WaitAsync(timeout.Token);
            lock (sync)
            {
                var now = clock.GetUtcNow();
                if (timeout.IsCancellationRequested || now < end || now >= end.AddSeconds(1) ||
                    end != verifiedEnd || generation != version) return;
                proofStatus = $"Unrolled:{candles.Count}/{keys.Length}";
                foreach (var b in keys)
                {
                    if (!contracts.TryGetValue(b.Key, out var s) || !ReferenceEquals(b, s.Contract) ||
                        !candles.TryGetValue(b.Key, out var bar) || !bar.Valid || bar.Volume <= 0 ||
                        s.LatestTrade.ToUnixTimeMilliseconds() > rows[b.Key].Epoch) continue;
                    ConfirmTail(s, new(end.AddMinutes(-1), bar, rows[b.Key]), end);
                }
            }
        }
        catch (Exception error)
        {
            lock (sync) if (end == verifiedEnd) proofStatus = error.GetType().Name;
        }
        finally { lock (sync) if (end == verifiedEnd) proofBusy = false; }
    }
}
