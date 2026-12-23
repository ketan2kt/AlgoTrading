using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class SensexContinuationFeed
{
    private DateTimeOffset repairEnd;
    private readonly Dictionary<int,string> repairs = [];

    internal Dictionary<int,string>? Repairs(DateTimeOffset end)
    {
        lock (sync) return repairEnd == end ? new(repairs) : null;
    }

    // At most two native reads per close across retries, route changes and
    // reconnects. Only a strike requested by the engine may consume a slot.
    // The ordinary stream and its existing four-second deadline never wait on HTTP.
    internal async Task RepairAsync(DateTimeOffset end, int strike, Panel? panel,
        Func<Binding, DateTimeOffset, CancellationToken, Task<GrowwHistoricalCandle?>> read,
        CancellationToken token)
    {
        Binding binding;
        long version;
        var start = end.AddMinutes(-1);
        var remaining = end.AddSeconds(1) - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(1) || token.IsCancellationRequested) return;
        lock (sync)
        {
            if (end < repairEnd) return;
            if (end != repairEnd) { repairEnd = end; repairs.Clear(); }
            if (repairs.Count >= 2 || repairs.ContainsKey(strike)) return;
            var matches = contracts.Values.Where(s => s.Contract.SignedStrike == strike).Take(2).ToArray();
            if (matches.Length != 1 || matches[0].Bars.ContainsKey(start)) return;
            binding = matches[0].Contract;
            if (panel != null && (panel.Generation != generation ||
                !ReferenceEquals(binding, panel.Contracts.GetValueOrDefault(strike)))) return;
            version = generation;
            repairs.Add(strike, "Pending");
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(remaining < TimeSpan.FromMilliseconds(500) ? remaining : TimeSpan.FromMilliseconds(500));
            var row = await read(binding, end, timeout.Token);
            lock (sync)
            {
                if (repairEnd != end) return;
                var now = clock.GetUtcNow();
                if (timeout.IsCancellationRequested || now < end || now >= end.AddSeconds(1) ||
                    version != generation || !contracts.TryGetValue(binding.Key, out var series) ||
                    !ReferenceEquals(series.Contract, binding))
                { repairs[strike] = "ExpiredOrChanged"; return; }
                if (series.Bars.ContainsKey(start)) { repairs[strike] = "StreamFirst"; return; }
                if (row == null || row.Volume <= 0 ||
                    GrowwHistoricalCandleImporter.ParseIndiaTimestamp(row.SourceTimestamp) != start)
                { repairs[strike] = "Missing"; return; }
                // Preserve the stream's own in-minute OI, not later OI. Mark at
                // the boundary so a normal native final can still supersede it.
                var bar = new Premium(row.Open, row.High, row.Low, row.Close, row.Volume, 0);
                if (!bar.Valid) { repairs[strike] = "Invalid"; return; }
                Bar(binding.Key, start, end, bar);
                repairs[strike] = "Recovered";
            }
        }
        catch (Exception error)
        {
            // No retry, provider switch or fabricated price on a failed read.
            lock (sync) if (repairEnd == end) repairs[strike] = error.GetType().Name;
        }
    }
}
