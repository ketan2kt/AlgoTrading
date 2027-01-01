namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class SensexContinuationFeed
{
    // One series of non-blocking reads per minute across all scorer passes and
    // route changes. One response can cover both sides and the comparison strip.
    // Leave room for transport and publication before 720 ms (comparisons)
    // and one second (selected strikes). No additional requests.
    private static readonly int[] CloseSlotsMs = [0, 325, 570, 810, 1300, 2700, 5200, 9500, 17000, 30500, 46000];
    private DateTimeOffset batchEnd;
    private bool batchRunning, needsLiquid;
    private int batchSlot, batchReads, batchRecovered;
    private string? batchResult;
    private readonly HashSet<int> lateNeeded = [];
    private readonly HashSet<int> comparisons = [];
    private readonly HashSet<int> deferred = [];

    // Reuse only the remaining early strip slots for a no-plan comparison.
    // No extra polling loop; hold no entry thread waiting for HTTP.
    internal bool DeferComparison(DateTimeOffset end, Panel panel, IReadOnlySet<int> missing, CancellationToken token)
    {
        if (missing.Count == 0 || snapshots == null || token.IsCancellationRequested) return false;
        var now = clock.GetUtcNow();
        if (now < end || now >= end.AddSeconds(4)) return false;
        lock (sync) if (batchEnd > end || !SameComparison(panel, missing)) return false;
        RequestBatch(end, panel, [], token, primeOnly: true, deferredKeys: missing);
        // The scorer has finished without a plan. A conflict read made at the
        // boundary can still have been too early; use one otherwise idle native
        // slot for this exact missing comparison, never extend its deadline.
        if (snapshots is ISensexConflictClose history && now >= end.AddMilliseconds(700) &&
            now < end.AddMilliseconds(900))
            foreach (var strike in missing)
                _ = RepairAsync(end, strike, panel, history.ReadOptionCloseAsync, token, spareComparison: true);
        return true;
    }

    internal bool ComparisonReady(DateTimeOffset end, Panel panel, IReadOnlySet<int> keys)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            return now >= end && now < end.AddSeconds(4) && keys.Count > 0 &&
                SameComparison(panel, keys) && keys.All(k =>
                    contracts[panel.Contracts[k].Key].Bars.TryGetValue(end.AddMinutes(-1), out var bar)
                    && bar.Valid && bar.Volume > 0);
        }
    }

    private bool SameComparison(Panel panel, IReadOnlySet<int> keys) =>
        generation == panel.Generation && keys.All(k => panel.Contracts.TryGetValue(k, out var b) &&
            ReferenceEquals(contracts.GetValueOrDefault(b.Key)?.Contract, b));

    // Optional comparisons share the first-second batch and proof budgets.
    // They must not keep the selected-contract retries running all minute.
    internal bool RequestComparisons(DateTimeOffset end, Panel panel, IReadOnlySet<int> missing,
        CancellationToken token)
    {
        if (snapshots == null || token.IsCancellationRequested || missing.Count == 0) return false;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (now < end || now >= end.AddMilliseconds(720) || generation != panel.Generation ||
                end < batchEnd || !missing.All(k => panel.Contracts.TryGetValue(k, out var b) &&
                    ReferenceEquals(contracts.GetValueOrDefault(b.Key)?.Contract, b))) return false;
        }
        Prime(end, token);
        Binding? disputedComparison = null;
        lock (sync)
        {
            if (batchEnd != end || generation != panel.Generation) return false;
            comparisons.UnionWith(missing);
            if (verifiedEnd == end && snapshots is ISensexConflictClose)
            {
                foreach (var strike in missing)
                    if (disputed.TryGetValue(strike, out var candidate) && candidate.Version == generation &&
                        ReferenceEquals(candidate.Contract, panel.Contracts.GetValueOrDefault(strike)) &&
                        contracts.TryGetValue(candidate.Contract.Key, out var series) &&
                        ReferenceEquals(candidate.Contract, series.Contract) &&
                        !series.Bars.ContainsKey(end.AddMinutes(-1)))
                    {
                        disputedComparison = candidate.Contract;
                        break;
                    }
            }
        }
        if (disputedComparison != null && snapshots is ISensexConflictClose final)
            _ = RepairAsync(end, disputedComparison.SignedStrike, panel, final.ReadOptionCloseAsync,
                token, disputedComparison, panel.Generation);
        CheckQuietStrikes(end, token, retry: true);
        return true;
    }

    // Start the same bounded reader independently of cash/database delivery.
    // The first close may have arrived for an unrelated strike.
    private DateTimeOffset primed;
    internal void Prime(DateTimeOffset end, CancellationToken token)
    {
        if (snapshots == null || token.IsCancellationRequested) return;
        lock (sync)
        {
            var now = clock.GetUtcNow();
            if (end <= primed || now < end || now >= end.AddSeconds(1) || contracts.Count == 0) return;
            primed = end;
        }
        RequestBatch(end, null, [], token, primeOnly: true);
    }

    internal sealed record CloseReport(int Reads, int Recovered, string? Result, int[] Pending,
        int Verified, int VerifiedReads, string? ProofStatus, Dictionary<int,string>? StrikeProof);
    internal CloseReport? BatchReport(DateTimeOffset end)
    {
        lock (sync) return batchEnd != end ? null :
            new(batchReads, batchRecovered, batchResult, lateNeeded.Order().ToArray(),
                verifiedEnd == end ? verified : 0, verifiedEnd == end ? verifiedReads : 0,
                verifiedEnd == end ? proofStatus : null,
                verifiedEnd == end ? strikeProof.Where(p => !p.Value.EndsWith(":Matched;", StringComparison.Ordinal) ||
                    p.Value.Count(c => c == ';') > 2).ToDictionary() : null);
    }

    internal void RequestBatch(DateTimeOffset end, Panel? panel, IReadOnlyCollection<int> required,
        CancellationToken token, bool primeOnly = false, IReadOnlySet<int>? deferredKeys = null)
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
                comparisons.Clear();
                deferred.Clear();
            }
            if (deferredKeys != null && panel != null && SameComparison(panel, deferredKeys))
                deferred.UnionWith(deferredKeys.Where(k =>
                    !contracts[panel.Contracts[k].Key].Bars.ContainsKey(end.AddMinutes(-1))));
            if (!primeOnly && required.Count == 0) needsLiquid = true;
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
                    if (batchSlot >= CloseSlotsMs.Length ||
                        (!needsLiquid && lateNeeded.Count == 0 &&
                            (deferred.Count == 0 || batchSlot >= 6 || now >= end.AddSeconds(4)) && (primed != end ||
                            batchSlot >= 3 || now >= end.AddSeconds(1))) ||
                        now < end || now >= end.AddMinutes(1))
                    {
                        batchRunning = false;
                        return;
                    }
                    // Never replay missed slots in a burst if selection started late.
                    while (batchSlot + 1 < CloseSlotsMs.Length && end.AddMilliseconds(CloseSlotsMs[batchSlot + 1]) <= now)
                        batchSlot++;
                    if (!needsLiquid && lateNeeded.Count == 0 && batchSlot >= 6)
                    { batchRunning = false; return; }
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
                    timeout.CancelAfter(clock.GetUtcNow() < end.AddMilliseconds(600)
                        ? TimeSpan.FromMilliseconds(320) : TimeSpan.FromMilliseconds(600));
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
