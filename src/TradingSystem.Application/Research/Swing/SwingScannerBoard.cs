namespace TradingSystem.Application.Research.Swing;

// Read-only research data. Deliberately has no order, position or execution interface.
public interface ISwingScanDataSource
{
    bool Enabled { get; }
    Task<IReadOnlyList<SwingDay>> IndexDaysAsync(string market, DateOnly through, CancellationToken token);
    Task<IReadOnlyList<SwingContract>> ContractsAsync(string market, CancellationToken token);
    Task<SwingDay?> ContractDayAsync(string key, DateOnly sessionDate, CancellationToken token);
}

public sealed record SwingScannerRow(string Contract, string Right, decimal Strike, DateOnly Expiry,
    int LotSize, decimal EntryReference, decimal IndicativeStop, decimal IndicativeTarget,
    decimal CapitalPerLot, string Status, SwingEntryPlan? EntryPlan);
public sealed record SwingScannerBoard(string Market, DateTimeOffset CheckedAt, DateOnly? AsOf,
    string Status, string? Setup, decimal? UnderlyingInvalidation,
    IReadOnlyList<SwingScannerRow> Rows, int UniverseCount, int EvaluatedCount,
    IReadOnlyList<string> Notes)
{
    public IReadOnlyList<DateOnly> SessionDates { get; init; } = [];
    public decimal? LastIndexClose { get; init; }
    public IReadOnlyList<SwingDay> CompletedDays { get; init; } = [];
}

// Bounded daily discovery, one scan at a time, cached for 15 minutes. No broker subscriptions.
public sealed class SwingScannerBoardService(ISwingScanDataSource source, TimeProvider clock) : IDisposable
{
    public const int MaximumContracts = 24;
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
            var scan = SwingOpportunityScanner.Scan(market, asOf, days, []);
            var notes = new List<string> { "Completed-session Upstox reference prices, not live quotes. The separate automatic engine verifies admission and executable depth.",
                "Entry is the session-close reference. Stop (30%) and target (2×) are indicative research levels, recalculated from any admitted fill; Bank Nifty also preserves its original decision-stop floor." };
            if (through.DayNumber - asOf.DayNumber > 4)
                return new(market, now, asOf, "Stale", null, null, [], 0, 0, ["Daily history is more than four calendar days behind the requested cutoff. Refresh the data connection."]);
            if (scan.Signal is null)
                return Remember(new(market, now, asOf, scan.Status, null, null, [], 0, 0, notes.Concat(scan.Reasons).ToArray()));
            var signal = scan.Signal;
            var all = (await source.ContractsAsync(market, ct)).Where(c => c.Market == market && c.Right == signal.Right &&
                c.Expiry.DayNumber - asOf.DayNumber is >= 14 and <= 120 && Math.Abs(c.Strike / signal.Spot - 1m) <= .025m)
                .OrderBy(c => Math.Abs(c.Strike - signal.Spot)).ThenBy(c => Math.Abs(c.Expiry.DayNumber - asOf.DayNumber - 45))
                .ThenBy(c => c.Key, StringComparer.Ordinal).ToArray();
            var snapshots = new List<SwingContractSnapshot>();
            var evaluated = 0;
            foreach (var contract in all.Take(MaximumContracts))
            {
                var day = await source.ContractDayAsync(contract.Key, asOf, ct);
                evaluated++;
                if (day is not null) snapshots.Add(new(contract, day));
            }
            scan = SwingOpportunityScanner.Scan(market, asOf, days, snapshots);
            if (all.Length > evaluated) notes.Add($"Bounded scan: nearest {evaluated} of {all.Length} in-range contracts evaluated. This is not an exhaustive option-universe scan.");
            if (snapshots.Count < evaluated) notes.Add($"{evaluated - snapshots.Count} evaluated contracts had no daily observation for this session.");
            notes.Add("Volume/OI eligibility uses the completed session. Candidates are not orders; see the automatic engine status for its selected contract and admission result.");
            var rows = scan.Candidates.Select(c => new SwingScannerRow(c.Contract.Key, c.Contract.Right, c.Contract.Strike,
                c.Contract.Expiry, c.Contract.LotSize, c.LastPremium, c.LastPremium * .7m, c.LastPremium * 2m,
                c.PremiumCapital, "Pending review", c.EntryPlan)).ToArray();
            if (rows.Length == 0) notes.Add("No eligible contract in the evaluated set; no opportunity is being presented as actionable.");
            return Remember(new(market, now, asOf, rows.Length == 0 ? "NoEligibleContract" : "PendingReview", signal.Setup,
                signal.Invalidation, rows, all.Length, evaluated, notes));
        }
        finally { gate.Release(); }

    }
    public void Dispose() => gate.Dispose();
}
