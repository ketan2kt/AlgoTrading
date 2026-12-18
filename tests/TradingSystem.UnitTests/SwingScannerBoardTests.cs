using TradingSystem.Application.Research.Swing;

namespace TradingSystem.UnitTests;

public sealed class SwingScannerBoardTests
{
    private static readonly DateOnly Day = new(2026, 11, 27);
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(5.5));
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }
    private sealed class Source : ISwingScanDataSource
    {
        public bool Enabled { get; set; } = true;
        public bool SessionData;
        public int MinuteReads;
        public Task<IReadOnlyList<SwingMinute>> SessionMinutesAsync(string market, string? contractKey, CancellationToken token)
        {
            MinuteReads++;
            var end = new DateTimeOffset(2026, 11, 30, 9, 45, 0, TimeSpan.FromMinutes(330));
            if (contractKey is not null)
                return Task.FromResult<IReadOnlyList<SwingMinute>>(
                    [new(end.AddMinutes(-16), 8, 9, 7, 8, 1500, 1000), new(end.AddMinutes(-1), 9, 12, 9, 10, 1200, 1100)]);
            var close = market == "NIFTY" ? 1008 : 1002;
            return Task.FromResult<IReadOnlyList<SwingMinute>>(Enumerable.Range(-30, SessionData ? 30 : 29)
                .Select(i => new SwingMinute(end.AddMinutes(i), 996, i == -1 ? close + 1 : 1000,
                    990, i == -1 ? close : 996, 0, 0)).ToArray());
        }
        public int Calls, Options;
        public DateOnly Through;
        public bool Missing, Stale, Flat;
        public int Count = 1;
        public Task<IReadOnlyList<SwingDay>> IndexDaysAsync(string market, DateOnly through, CancellationToken token)
        {
            Calls++; Through = through;
            var end = Stale ? Day.AddDays(-10) : Day;
            return Task.FromResult<IReadOnlyList<SwingDay>>(Enumerable.Range(0, 26).Select(i =>
            {
                if (!Flat) return i == 25 ? new SwingDay(end, 996, 1006, 990, 1002) :
                    new SwingDay(end.AddDays(i - 25), 1005, 1040, 990, 1005);
                var close = 100m;
                return new SwingDay(end.AddDays(i - 25), close, close + 1, close - 1, close);
            }).ToArray());
        }
        public Task<IReadOnlyList<SwingContract>> ContractsAsync(string market, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<SwingContract>>(Enumerable.Range(0, Count).Select(i =>
                new SwingContract("key-" + i, market, market == "SENSEX" ? "BSE" : "NSE", "CE", 1000 + i % 10,
                    Day.AddDays((SessionData ? 13 : 22) + i / 10), 20)).ToArray());
        public Task<SwingDay?> ContractDayAsync(string key, DateOnly date, CancellationToken token)
        {
            Interlocked.Increment(ref Options);
            return Task.FromResult<SwingDay?>(Missing ? null : new(date, 10, 11, 9, 10, 2000, 1000));
        }
    }

    [Theory]
    [InlineData("NIFTY", true)]
    [InlineData("SENSEX", true)]
    public async Task AllMarketsExposeDatedPendingReferenceLevelsWithoutCreatingEntries(string market, bool bounded)
    {
        var source = new Source(); using var board = new SwingScannerBoardService(source, new Clock());
        var result = await board.ReadAsync(market, default);
        Assert.Equal(Day, result.AsOf); Assert.Equal("PendingReview", result.Status);
        var row = Assert.Single(result.Rows);
        Assert.Equal(10m, row.EntryReference); Assert.Equal(7m, row.IndicativeStop); Assert.Equal(20m, row.IndicativeTarget);
        Assert.Equal(200m, row.CapitalPerLot); Assert.Equal("Pending review", row.Status);
        Assert.Equal(bounded, row.EntryPlan is not null);
        Assert.Contains(result.Notes, x => x.Contains("not live quotes"));
    }
    [Fact]
    public async Task RepeatedRefreshesAreCachedAndMarketCachesAreIndependent()
    {
        var source = new Source(); var clock = new Clock(); using var board = new SwingScannerBoardService(source, clock);
        var first = await board.ReadAsync("NIFTY", default);
        Assert.Same(first, await board.ReadAsync("NIFTY", default)); Assert.Equal(1, source.Calls);
        await board.ReadAsync("SENSEX", default); Assert.Equal(2, source.Calls);
        clock.Now = clock.Now.AddMinutes(16); await board.ReadAsync("NIFTY", default); Assert.Equal(3, source.Calls); Assert.Equal(2, source.Options);
    }
    [Fact]
    public async Task ScanUsesCompletedSessionCutoffAndDoesNotInventAWeekendBar()
    {
        var source = new Source(); var clock = new Clock { Now = new(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(5.5)) };
        using var board = new SwingScannerBoardService(source, clock);
        var result = await board.ReadAsync("NIFTY", default);
        Assert.Equal(new DateOnly(2026, 11, 29), source.Through); Assert.Equal(Day, result.AsOf);
    }
    [Fact]
    public async Task BoundedUniverseAndMissingContractDataAreDisclosed()
    {
        var source = new Source { Count = 70, Missing = true }; using var board = new SwingScannerBoardService(source, new Clock());
        var result = await board.ReadAsync("NIFTY", default);
        Assert.Empty(result.Rows); Assert.Equal(64, source.Options); Assert.Equal(70, result.UniverseCount);
        Assert.Equal("NoEligibleContract", result.Status);
        Assert.Contains(result.Notes, x => x.Contains("not an exhaustive"));
        Assert.Contains(result.Notes, x => x.Contains("64 evaluated contracts had no daily observation"));
    }
    [Theory]
    [InlineData(false, false, false, "Unavailable")]
    [InlineData(true, true, false, "Stale")]
    [InlineData(true, false, true, "NoSetup")]
    public async Task UnavailableStaleAndNoSetupNeverAppearReady(bool enabled, bool stale, bool flat, string status)
    {
        var source = new Source { Enabled = enabled, Stale = stale, Flat = flat };
        using var board = new SwingScannerBoardService(source, new Clock());
        var result = await board.ReadAsync("SENSEX", default);
        Assert.Equal(status, result.Status); Assert.Empty(result.Rows); Assert.Equal(0, source.Options);
    }
    [Theory]
    [InlineData("NIFTY")]
    [InlineData("SENSEX")]
    public async Task LateLastMinuteRecoversWithoutRefreshingOrMutatingTheOpeningBoard(string market)
    {
        var end = new DateTimeOffset(2026, 11, 30, 9, 45, 0, TimeSpan.FromMinutes(330));
        var clock = new Clock { Now = end.AddSeconds(10) };
        var source = new Source { Count = 7 };
        using var scanner = new SwingScannerBoardService(source, clock);
        var daily = await scanner.ReadAsync(market, default);
        Assert.Equal("MissingIndex", (await scanner.ReadSessionAsync(daily, end, default)).Status);
        source.SessionData = true;
        clock.Now = end.AddMinutes(1);
        var scan = await scanner.ReadSessionAsync(daily, end, default);
        Assert.Equal("Candidate", scan.Status);
        Assert.NotNull(scan.Pick);
        Assert.Null(daily.Session);
        Assert.Same(daily, await scanner.ReadAsync(market, default));
        clock.Now = end.AddMinutes(3);
        Assert.Equal("Unavailable", (await scanner.ReadSessionAsync(daily, end, default)).Status);
        Assert.Equal(2 + SwingSessionPolicy.MaxContracts, source.MinuteReads);
    }
    [Fact]
    public async Task UnsupportedMarketDoesNotReadProvider()
    {
        var source = new Source(); using var board = new SwingScannerBoardService(source, new Clock());
        await Assert.ThrowsAsync<ArgumentException>(() => board.ReadAsync("OTHER", default)); Assert.Equal(0, source.Calls);
    }
}
