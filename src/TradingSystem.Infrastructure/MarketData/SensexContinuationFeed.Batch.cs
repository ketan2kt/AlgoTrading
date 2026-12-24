namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class SensexContinuationFeed
{
    // One series of non-blocking reads per minute across all scorer passes and
    // route changes. One response can cover both sides and the comparison strip.
    private static readonly int[] CloseSlotsMs = [0, 450, 1200, 2700, 5200, 9500, 17000, 30500, 46000];
    private DateTimeOffset batchEnd;
    private bool batchRunning, needsLiquid;
    private int batchSlot, batchReads, batchRecovered;
    private string? batchResult;
    private readonly HashSet<int> lateNeeded = [];

    internal sealed record CloseReport(int Reads, int Recovered, string? Result, int[] Pending);
    internal CloseReport? BatchReport(DateTimeOffset end)
    {
        lock (sync) return batchEnd != end ? null :
            new(batchReads, batchRecovered, batchResult, lateNeeded.Order().ToArray());
    }

    internal void RequestBatch(DateTimeOffset end, Panel? panel, IReadOnlyCollection<int> required,
        CancellationToken token)
    {
        if (snapshots == null || token.IsCancellationRequested) return;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (now < end || now >= end.AddMinutes(1) || end < batchEnd ||
                panel != null && generation != panel.Generation) return;
            if (end != batchEnd)
            {
                batchEnd = end;
                needsLiquid = batchRunning = false;
                batchSlot = batchReads = batchRecovered = 0;
                batchResult = null;
                lateNeeded.Clear();
            }
            if (required.Count == 0) needsLiquid = true;
            foreach (var k in required)
                if (contracts.Values.Any(s => s.Contract.SignedStrike == k &&
                    !s.Bars.ContainsKey(end.AddMinutes(-1)) && (panel == null ||
                    ReferenceEquals(panel.Contracts.GetValueOrDefault(k), s.Contract)))) lateNeeded.Add(k);
            if (batchRunning || batchSlot >= CloseSlotsMs.Length) return;
            batchRunning = true;
        }
        _ = FillMissingClosesAsync(end, snapshots, token);
    }

    private async Task FillMissingClosesAsync(DateTimeOffset end, ISensexOptionSnapshots reader,
        CancellationToken token)
    {
        var start = end.AddMinutes(-1);
        try
        {
            while (!token.IsCancellationRequested)
            {
                Binding[] missing;
                long version;
                TimeSpan wait;
                lock (sync)
                {
                    if (end != batchEnd) return;
                    if (needsLiquid && Ready(start, null)) needsLiquid = false;
                    var now = clock.GetUtcNow();
                    if ((!needsLiquid && lateNeeded.Count == 0) || batchSlot >= CloseSlotsMs.Length ||
                        now < end || now >= end.AddMinutes(1))
                    {
                        batchRunning = false;
                        return;
                    }
                    // Never replay missed slots in a burst if selection started late.
                    while (batchSlot + 1 < CloseSlotsMs.Length && end.AddMilliseconds(CloseSlotsMs[batchSlot + 1]) <= now)
                        batchSlot++;
                    wait = end.AddMilliseconds(CloseSlotsMs[batchSlot]) - now;
                    missing = wait > TimeSpan.Zero ? [] : contracts.Values
                        .Where(s => !s.Bars.ContainsKey(start)).Select(s => s.Contract).ToArray();
                    if (wait <= TimeSpan.Zero)
                    {
                        if (missing.Length == 0) { batchRunning = false; return; }
                        batchSlot++;
                        batchReads++;
                    }
                    version = generation;
                }
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, clock, token);
                    continue;
                }
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromMilliseconds(600));
                    var rows = await reader.ClosesAsync(missing, end, timeout.Token).WaitAsync(timeout.Token);
                    lock (sync)
                    {
                        if (end != batchEnd) return;
                        var now = clock.GetUtcNow();
                        if (timeout.IsCancellationRequested || now < end || now >= end.AddMinutes(1) ||
                            version != generation)
                        { batchResult = "ExpiredOrChanged"; continue; }
                        batchResult = rows.Count == 0 ? "NotPublished" : "Received";
                        foreach (var b in missing)
                        {
                            if (!contracts.TryGetValue(b.Key, out var series) ||
                                !ReferenceEquals(series.Contract, b) || series.Bars.ContainsKey(start) ||
                                !rows.TryGetValue(b.Key, out var row) || !row.Valid || row.Volume <= 0) continue;
                            // Bind to the close boundary, so a later native final wins.
                            // Bar retains only the OI observed in the original minute.
                            Bar(b.Key, start, end, row);
                            batchRecovered++;
                        }
                    }
                }
                catch (Exception error)
                {
                    lock (sync) if (batchEnd == end) batchResult = error.GetType().Name;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        lock (sync) if (batchEnd == end) batchRunning = false;
    }
}
