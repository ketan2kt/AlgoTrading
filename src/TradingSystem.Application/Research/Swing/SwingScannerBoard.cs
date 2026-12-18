namespace TradingSystem.Application.Research.Swing;

// Read-only research data. Deliberately has no order, position or execution interface.
public interface ISwingScanDataSource
{
    bool Enabled { get; }
    Task<IReadOnlyList<SwingDay>> IndexDaysAsync(string market, DateOnly through, CancellationToken token);
    Task<IReadOnlyList<SwingContract>> ContractsAsync(string market, CancellationToken token);
    Task<SwingDay?> ContractDayAsync(string key, DateOnly sessionDate, CancellationToken token);
    Task<IReadOnlyList<SwingMinute>> SessionMinutesAsync(string market, string? contractKey, CancellationToken token);
}

public sealed record SwingScannerRow(string Contract, string Right, decimal Strike, DateOnly Expiry,
    int LotSize, decimal EntryReference, decimal IndicativeStop, decimal IndicativeTarget,
    decimal CapitalPerLot, string Status, SwingEntryPlan? EntryPlan)
{
    public decimal? SpotForDouble { get; init; }
    public decimal? EntryBoundary { get; init; }
    // Frozen with the selected contract; never roll these forward while pending.
    public decimal SignalSpot { get; init; }
    public decimal DailyRange { get; init; }
}
public sealed record SwingScannerBoard(string Market, DateTimeOffset CheckedAt, DateOnly? AsOf,
    string Status, string? Setup, decimal? UnderlyingInvalidation,
    IReadOnlyList<SwingScannerRow> Rows, int UniverseCount, int EvaluatedCount,
    IReadOnlyList<string> Notes)
{
    public IReadOnlyList<DateOnly> SessionDates { get; init; } = [];
    public decimal? LastIndexClose { get; init; }
    public IReadOnlyList<SwingDay> CompletedDays { get; init; } = [];
    public SwingSessionScan? Session { get; init; }
}

// Bounded daily discovery, one scan at a time, cached for 15 minutes. No broker subscriptions.
public sealed class SwingScannerBoardService(ISwingScanDataSource source, TimeProvider clock) : IDisposable
{
    public const int MaximumContracts = 64;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, SwingScannerBoard> cache = new(StringComparer.Ordinal);
    public async Task<SwingScannerBoard> ReadAsync(string market, CancellationToken token)
    {
        if (!SwingOpportunityScanner.Markets.Contains(market)) throw new ArgumentException("Unsupported market.");
        await gate.WaitAsync(token);
        try
        {
            var now = clock.GetUtcNow();
            if (cache.TryGetValue(market, out var cached) && now - cached.CheckedAt < TimeSpan.FromMinutes(15)) return cached;
            SwingScannerBoard Empty(string status, params string[] notes) => new(market, now, null, status, null, null, [], 0, 0, notes);
            if (!source.Enabled) return Empty("Unavailable", "The read-only Upstox data connection is not configured.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var ct = timeout.Token;
            var india = now.ToOffset(TimeSpan.FromHours(5.5));
            var through = DateOnly.FromDateTime(india.DateTime);
            if (india.TimeOfDay < new TimeSpan(15, 40, 0)) through = through.AddDays(-1);
            var days = (await source.IndexDaysAsync(market, through, ct)).Where(x => x.Date <= through).OrderBy(x => x.Date).ToArray();
            if (days.Length == 0) return Empty("Unavailable", "No completed daily index observations were returned.");
            var asOf = days[^1].Date;
            SwingScannerBoard Remember(SwingScannerBoard value)
            {
                var saved = value with { SessionDates = days.Select(x => x.Date).ToArray(), LastIndexClose = days[^1].Close, CompletedDays = days };
                cache[market] = saved; return saved;
            }
            // Explicitly dated completed-session research, never advertised as a live executable quote.
            var signal = SwingMultiplierPolicy.Detect(market, days);
            var notes = new List<string> { "Completed-session Upstox reference prices, not live quotes. The separate automatic engine verifies admission and executable depth.",
                "Entry is the session-close reference. Stop (30%) and target (2×) are indicative research levels, recalculated from any admitted fill." };
            if (through.DayNumber - asOf.DayNumber > 4)
                return new(market, now, asOf, "Stale", null, null, [], 0, 0, ["Daily history is more than four calendar days behind the requested cutoff. Refresh the data connection."]);
            if (signal is null)
                return Remember(new(market, now, asOf, days.Length < 21 ? "WarmingUp" : "NoSetup", null, null, [], 0, 0,
                    [.. notes, "Waiting for a completed support reclaim or resistance rejection with room to move."]));
            if (cached?.AsOf == asOf && cached.Rows.Count > 0 && cached.CompletedDays.SequenceEqual(days))
                return Remember(cached with { CheckedAt = now });
            var all = SwingMultiplierPolicy.Universe(signal, await source.ContractsAsync(market, ct));
            var evaluated = Math.Min(MaximumContracts, all.Length);
            var snapshots = new SwingContractSnapshot?[evaluated];
            await Parallel.ForEachAsync(Enumerable.Range(0, evaluated),
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, async (i, cancellation) =>
                {
                    var day = await source.ContractDayAsync(all[i].Key, asOf, cancellation);
                    if (day is not null) snapshots[i] = new(all[i], day);
                });
            if (all.Length > evaluated) notes.Add($"Bounded scan: {evaluated} of {all.Length} contracts across expiries. This is not an exhaustive option-universe scan.");
            var missing = snapshots.Count(x => x is null);
            if (missing > 0) notes.Add($"{missing} evaluated contracts had no daily observation for this session.");
            notes.Add("Ranked by index movement needed to double the premium within the recent range. Constant volatility estimate, not a forecast.");
            var rows = SwingMultiplierPolicy.Rank(signal, snapshots.OfType<SwingContractSnapshot>());
            if (rows.Length == 0) notes.Add("No eligible contract in the evaluated set; no opportunity is being presented as actionable.");
            return Remember(new(market, now, asOf, rows.Length == 0 ? "NoEligibleContract" : "PendingReview", signal.Setup,
                signal.Invalidation, rows, all.Length, evaluated, notes));
        }
        finally { gate.Release(); }

    }
    // Outside the daily cache lock: neither a slow option nor another index may hold up management.
    public async Task<SwingSessionScan> ReadSessionAsync(SwingScannerBoard board, DateTimeOffset end, CancellationToken token)
    {
        if (!SwingSessionPolicy.Fresh(end, clock.GetUtcNow()) || !source.Enabled ||
            board.Status is "Stale" or "Unavailable" || board.CompletedDays.Count < 20 ||
            board.AsOf != board.CompletedDays[^1].Date || !SwingOpportunityScanner.Markets.Contains(board.Market))
            return new(end, "Unavailable");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var minutes = await source.SessionMinutesAsync(board.Market, null, ct);
        var bars = SwingSessionPolicy.IndexBars(minutes, end);
        if (bars.Length == 0) return new(end, "MissingIndex");
        var signal = SwingSessionPolicy.Detect(board.Market, board.CompletedDays, bars);
        if (signal is null) return new(end, "NoSetup");
        var contracts = SwingSessionPolicy.Universe(signal, await source.ContractsAsync(board.Market, ct));
        var observations = new Dictionary<SwingContract, SwingMinute[]>();
        foreach (var contract in contracts)
        {
            var history = await source.SessionMinutesAsync(board.Market, contract.Key, ct);
            observations.Add(contract, SwingSessionPolicy.OptionMinutes(history, end));
        }
        return SwingSessionPolicy.Rank(signal, end, observations);
    }

    public void Dispose() => gate.Dispose();
}
