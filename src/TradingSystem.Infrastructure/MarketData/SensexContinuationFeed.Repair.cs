using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;

namespace TradingSystem.Infrastructure.MarketData;

internal interface ISensexConflictClose
{
    Task<GrowwHistoricalCandle?> ReadOptionCloseAsync(SensexContinuationFeed.Binding binding,
        DateTimeOffset end, CancellationToken token);
}

internal sealed partial class SensexContinuationFeed
{
    private DateTimeOffset repairEnd;
    private int? conflictStrike;
    private string? conflictStatus;
    private readonly Dictionary<int,string> repairs = [];
    private int nativeReads;

    internal Dictionary<int,string>? Repairs(DateTimeOffset end)
    {
        lock (sync)
        {
            if (repairEnd != end) return null;
            var report = new Dictionary<int, string>(repairs);
            if (conflictStrike is { } strike) report.TryAdd(strike, "Conflict:" + conflictStatus);
            return report;
        }
    }

    // Two native reads remain reserved for the engine. One conflicting
    // stream print can be checked independently, once, across all retries.
    // The ordinary stream and its existing four-second deadline never wait on HTTP.
    internal async Task RepairAsync(DateTimeOffset end, int strike, Panel? panel,
        Func<Binding, DateTimeOffset, CancellationToken, Task<GrowwHistoricalCandle?>> read,
        CancellationToken token, Binding? conflict = null, long? expectedGeneration = null,
        bool spareComparison = false)
    {
        Binding binding;
        long version;
        var start = end.AddMinutes(-1);
        var remaining = end.AddSeconds(1) - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(1) || token.IsCancellationRequested) return;
        lock (sync)
        {
            if (spareComparison && (end != repairEnd || end != batchEnd || panel == null ||
                nativeReads != 0 || lateNeeded.Count != 0 || conflictStrike != strike ||
                conflictStatus != "Missing" || !deferred.Contains(strike) ||
                !disputed.TryGetValue(strike, out var dispute) || dispute.Version != generation ||
                !ReferenceEquals(dispute.Contract, panel.Contracts.GetValueOrDefault(strike)))) return;
            if (end < repairEnd || expectedGeneration.HasValue && expectedGeneration != generation) return;
            if (end != repairEnd) { repairEnd = end; repairs.Clear(); conflictStrike = null; nativeReads = 0; }
            if (repairs.ContainsKey(strike)) return;
            if (conflict != null ? conflictStrike.HasValue : nativeReads >= 2) return;
            var matches = contracts.Values.Where(s => s.Contract.SignedStrike == strike).Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Bars.ContainsKey(start)) return;
            binding = matches[0].Contract;
            if (conflict != null && !ReferenceEquals(conflict, binding)) return;
            if (panel != null && (panel.Generation != generation ||
                !ReferenceEquals(binding, panel.Contracts.GetValueOrDefault(strike)))) return;
            version = generation;
            if (conflict != null) conflictStrike = strike;
            else nativeReads++;
            Record("Pending");
        }
        void Record(string status)
        {
            if (conflict != null) conflictStatus = status;
            else repairs[strike] = status;
        }
        try
        {
            async Task<GrowwHistoricalCandle?> FetchAsync()
            {
                var left = end.AddSeconds(1) - clock.GetUtcNow();
                if (left <= TimeSpan.Zero) return null;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(left < TimeSpan.FromMilliseconds(500) ? left : TimeSpan.FromMilliseconds(500));
                var result = await read(binding, end, timeout.Token).WaitAsync(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                return result;
            }
            var row = await FetchAsync();
            // A verified contract can have no final published yet. Leave priority
            // to a different required strike, then reuse only an unspent read.
            if (row == null && conflict == null && !spareComparison)
            {
                // At ~520ms the normal batch is already doing a third proof.
                // Spread the spare history slot into the remaining publication
                // window instead of sampling the same stale snapshot twice.
                var wait = end.AddMilliseconds(700) - clock.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, token);
                bool retry;
                lock (sync)
                {
                    var now = clock.GetUtcNow();
                    retry = repairEnd == end && nativeReads < 2 && now >= end.AddMilliseconds(700) &&
                        now < end.AddMilliseconds(790) && generation == version &&
                        contracts.TryGetValue(binding.Key, out var current) &&
                        ReferenceEquals(current.Contract, binding) && !current.Bars.ContainsKey(start);
                    if (retry) nativeReads++;
                }
                if (retry) row = await FetchAsync();
            }
            lock (sync)
            {
                if (repairEnd != end) return;
                var now = clock.GetUtcNow();
                if (token.IsCancellationRequested || now < end || now >= end.AddSeconds(1) ||
                    version != generation || !contracts.TryGetValue(binding.Key, out var series) ||
                    !ReferenceEquals(series.Contract, binding))
                { Record("ExpiredOrChanged"); return; }
                if (series.Bars.ContainsKey(start)) { Record("StreamFirst"); return; }
                if (row == null || row.VolumeOmitted || row.Volume <= 0 ||
                    GrowwHistoricalCandleImporter.ParseIndiaTimestamp(row.SourceTimestamp) != start)
                { Record("Missing"); return; }
                // Preserve the stream's own in-minute OI, not later OI. Mark at
                // the boundary so a normal native final can still supersede it.
                var bar = new Premium(row.Open, row.High, row.Low, row.Close, row.Volume, 0);
                if (!bar.Valid) { Record("Invalid"); return; }
                Bar(binding.Key, start, end, bar);
                Record("Recovered");
            }
        }
        catch (Exception error)
        {
            // No retry, provider switch or fabricated price on a failed read.
            lock (sync) if (repairEnd == end) Record(error.GetType().Name);
        }
    }
}
