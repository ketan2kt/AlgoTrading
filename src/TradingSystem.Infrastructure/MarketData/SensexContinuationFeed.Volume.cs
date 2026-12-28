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
    internal readonly record struct TradeStamp(long Epoch, decimal Price, long Total)
    {
        // A seconds-resolution quote may describe the same exchange print as
        // the millisecond feed. Never accept proximity alone: require the exact
        // cumulative volume and price of the latest trade in that same second.
        internal bool Corroborates(TradeStamp stream) => this == stream ||
            Epoch % 1000 == 0 && stream.Epoch > Epoch && stream.Epoch - Epoch < 1000 &&
            Price == stream.Price && Total == stream.Total && Total > 0;
    }
    private sealed record LastMinute(DateTimeOffset Start, Premium Candle, TradeStamp Stamp);
    private DateTimeOffset verifiedEnd;
    private int verified, verifiedReads;
    private string? proofStatus;
    private bool proofBusy;
    private DateTimeOffset nextProof;
    private readonly Dictionary<int, string> strikeProof = [];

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
        nextProof = default;
        strikeProof.Clear();
    }

    // The first full quote can precede
    // the exchange rollover, or disagree with a trade arriving during the read.
    // Re-read all three legs; never carry evidence across attempts.
    internal void CheckQuietStrikes(DateTimeOffset end, CancellationToken token, bool retry = false)
    {
        if (snapshots is not ISensexVolumeCheck reader || token.IsCancellationRequested) return;
        Binding[] keys;
        long version;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (end < verifiedEnd || now < end || now >= end.AddSeconds(1)) return;
            BeginProof(end);
            if (proofBusy || verifiedReads >= 3 || now < nextProof ||
                (!retry && verifiedReads != 0) || (retry && (batchEnd != end || now >= end.AddMilliseconds(900)))) return;
            var start = end.AddMinutes(-1);
            var needAny = retry && needsLiquid && !Ready(start, null);
            // If cash/peer inputs stall, the scorer may not yet have named
            // comparison strikes. Use one existing retry slot on the primed
            // strip, before the scorer starts. Reserve the final slot for
            // explicit requests. Never enlarge the per-minute call budget.
            var warmMissing = retry && primed == end && verifiedReads == 1 &&
                lateNeeded.Count == 0 && comparisons.Count == 0 && now < end.AddMilliseconds(500);
            keys = contracts.Values.Where(s => (reader is ISensexUnrolledCheck || s.Tail?.Start == start) &&
                    (!retry || needAny || warmMissing || lateNeeded.Contains(s.Contract.SignedStrike) ||
                        now < end.AddMilliseconds(720) && comparisons.Contains(s.Contract.SignedStrike)) &&
                    !s.Bars.ContainsKey(start))
                .Select(s => s.Contract).ToArray();
            if (keys.Length == 0) return;
            version = generation;
            proofBusy = true;
            verifiedReads++;
            nextProof = now.AddMilliseconds(210);
            foreach (var b in keys) TraceProof(b, "Reading");
        }
        _ = ConfirmQuietAsync(reader, keys, version, end, token);
    }

    private void TraceProof(Binding b, string outcome)
    {
        var strike = b.SignedStrike;
        var elapsed = (int)(clock.GetUtcNow() - verifiedEnd).TotalMilliseconds;
        strikeProof[strike] = $"{strikeProof.GetValueOrDefault(strike)}{elapsed}:{outcome};";
    }

    private static bool Conflicts(Series series, TradeStamp stamp, DateTimeOffset end)
    {
        var last = series.LatestTrade.ToUnixTimeMilliseconds();
        return last > stamp.Epoch && (series.LatestTrade >= end ||
            series.CurrentBook is not { Source: "Upstox", Volume: > 0 and <= long.MaxValue } book ||
            book.LastTradeTimeEpochMilliseconds != last || !decimal.IsInteger(book.Volume.Value) ||
            !stamp.Corroborates(new(last, book.LastPrice, (long)book.Volume.Value)));
    }

    private async Task ConfirmQuietAsync(ISensexVolumeCheck reader, Binding[] keys, long version,
        DateTimeOffset end, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            var budget = end.AddSeconds(1) - clock.GetUtcNow();
            if (budget <= TimeSpan.Zero) return;
            timeout.CancelAfter(budget < TimeSpan.FromMilliseconds(850) ? budget : TimeSpan.FromMilliseconds(850));
            var rows = await reader.ReadStampsAsync(keys, end, timeout.Token).WaitAsync(timeout.Token);
            Binding? conflict = null;
            void Prefer(Binding b)
            {
                if (conflict == null || lateNeeded.Contains(b.SignedStrike) ||
                    comparisons.Contains(b.SignedStrike) && !lateNeeded.Contains(conflict.SignedStrike))
                    conflict = b;
            }
            lock (sync)
            {
                var now = clock.GetUtcNow();
                if (timeout.IsCancellationRequested || now < end || now >= end.AddSeconds(1) ||
                    end != verifiedEnd || generation != version) return;
                proofStatus = rows.Count == 0 ? "NoFreshStamp" : "Checked";
                foreach (var b in keys)
                {
                    if (!contracts.TryGetValue(b.Key, out var series) || !ReferenceEquals(b, series.Contract))
                    { TraceProof(b, "ChangedContract"); continue; }
                    if (series.Bars.ContainsKey(end.AddMinutes(-1))) { TraceProof(b,"AlreadyClosed"); continue; }
                    if (!rows.TryGetValue(b.Key, out var trade)) { TraceProof(b, "NoPriorStamp"); continue; }
                    if (series.LatestTrade < end && Conflicts(series, trade, end)) Prefer(b);
                    if (series.Tail is not { } tail || tail.Start.AddMinutes(1) != end || trade != tail.Stamp ||
                        series.LatestTrade.ToUnixTimeMilliseconds() > trade.Epoch) continue;
                    ConfirmTail(series, tail, end);
                    TraceProof(b,"Tail");
                }
                keys = keys.Where(b => rows.ContainsKey(b.Key) && contracts.TryGetValue(b.Key, out var s) &&
                    ReferenceEquals(b, s.Contract) && !s.Bars.ContainsKey(end.AddMinutes(-1))).ToArray();
            }
            if (keys.Length == 0 || reader is not ISensexUnrolledCheck verifier) return;
            // The first stamp alone can rule out the provisional row. Start
            // the independent final read before two further network trips.
            if (conflict != null && reader is ISensexConflictClose early)
            {
                _ = RepairAsync(end, conflict.SignedStrike, null, early.ReadOptionCloseAsync,
                    token, conflict, version);
                conflict = null;
            }
            var candles = await verifier.ReadUnrolledAsync(keys, end, rows, timeout.Token).WaitAsync(timeout.Token);
            lock (sync)
            {
                var now = clock.GetUtcNow();
                if (timeout.IsCancellationRequested || now < end || now >= end.AddSeconds(1) ||
                    end != verifiedEnd || generation != version) return;
                proofStatus = $"Unrolled:{candles.Count}/{keys.Length}";
                foreach (var b in keys)
                {
                    if (!contracts.TryGetValue(b.Key, out var s) || !ReferenceEquals(b, s.Contract))
                    { TraceProof(b, "ChangedContract"); continue; }
                    if (s.Bars.ContainsKey(end.AddMinutes(-1))) { TraceProof(b,"AlreadyClosed"); continue; }
                    if (!candles.TryGetValue(b.Key, out var bar) || !bar.Valid || bar.Volume <= 0)
                    { TraceProof(b,"NoMatch"); continue; }
                    var stamp = rows[b.Key];
                    var last = s.LatestTrade.ToUnixTimeMilliseconds();
                    if (last > stamp.Epoch)
                    {
                        if (Conflicts(s, stamp, end))
                        {
                            TraceProof(b, s.LatestTrade >= end ? "NextPrint" : "NewerPrint");
                            if (s.LatestTrade < end) Prefer(b);
                            continue;
                        }
                        TraceProof(b, "VolumeMatched");
                    }
                    ConfirmTail(s, new(end.AddMinutes(-1), bar, rows[b.Key]), end);
                    TraceProof(b,"Matched");
                }
            }
            // Do not use the disputed unrolled row. Race the unchanged stream
            // against a provider-published minute for this exact contract only.
            if (conflict != null && reader is ISensexConflictClose final)
                _ = RepairAsync(end, conflict.SignedStrike, null, final.ReadOptionCloseAsync,
                    token, conflict, version);
        }
        catch (Exception error)
        {
            lock (sync) if (end == verifiedEnd) proofStatus = error.GetType().Name;
        }
        finally { lock (sync) if (end == verifiedEnd) proofBusy = false; }
    }
}
