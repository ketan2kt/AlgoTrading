using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Api;
using TradingSystem.Application.Execution;

namespace TradingSystem.IntegrationTests;

public sealed class HistoricalGapReplayJobTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("gap-replay-job-tests-");
    private static readonly DateOnly Date = new(2026, 11, 12);
    private static readonly string[] ExpectedMarkets = ["NIFTY", "SENSEX", "BANKNIFTY"];
    private static readonly string[] ExpectedRequests = ["nifty", "sensex", "sensex", "bank-nifty"];

    [Fact]
    public async Task LostAcknowledgmentRetryFindsTheSameJobEvenAfterItCompletes()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var archive = new Archive();
        using var services = Services(archive);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var requestId = Guid.NewGuid();
        var original = Assert.IsType<GapReplayJob>(await jobs.EnqueueAsync(Date, "bank-nifty", default, requestId));
        Assert.Equal(requestId, original.Id);
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        await worker.RunNextAsync(default);
        var retry = Assert.IsType<GapReplayJob>(await jobs.EnqueueAsync(Date, "bank-nifty", default, requestId));
        Assert.Equal(requestId, retry.Id);
        Assert.Equal("Completed", retry.Status);
        Assert.Null(await jobs.EnqueueAsync(Date, "nifty", default, requestId));
        await worker.RunNextAsync(default);
        Assert.Equal("bank-nifty", Assert.Single(archive.Requested));
    }

    [Fact]
    public async Task RestartResumesAtFirstUnfinishedMarketAndPublishesOneCompleteReport()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var archive = new Archive();
        using var services = Services(archive);
        using var first = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = Assert.IsType<GapReplayJob>(await first.EnqueueAsync(Date, null, default));
        Assert.Equal(job.Id, (await first.EnqueueAsync(Date, null, default))!.Id);
        using (var worker = Worker(first, services, clock)) await worker.RunNextAsync(default);
        Assert.Equal("nifty", Assert.Single(archive.Requested));

        // Cancel a running market, as when Azure stops the website process.
        using (var shutdown = new CancellationTokenSource())
        using (var worker = Worker(first, services, clock))
        {
            archive.Interrupt = shutdown;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.RunNextAsync(shutdown.Token));
        }
        var interrupted = Assert.IsType<GapReplayJob>(await first.ReadAsync(job.Id, default));
        Assert.Equal("Running", interrupted.Status);
        Assert.Single(interrupted.CompletedMarkets!);
        Assert.Null(interrupted.Report);

        using var restarted = new HistoricalGapReplayJobs(clock, directory.FullName);
        using var replacement = Worker(restarted, services, clock);
        await replacement.RunNextAsync(default);
        await replacement.RunNextAsync(default);
        await replacement.RunNextAsync(default);
        var saved = Assert.IsType<GapReplayJob>(await restarted.ReadAsync(job.Id, default));
        Assert.Equal("Completed", saved.Status);
        Assert.Equal(ExpectedMarkets, saved.Report!.Markets.Select(m => m.Market));
        Assert.Equal(ExpectedRequests, archive.Requested);
    }

    [Fact]
    public async Task WorkerDefersDuringTradingAndStopsRetryingAfterThreeFailures()
    {
        var clock = new Clock(new(2026, 11, 13, 5, 0, 0, TimeSpan.Zero));
        var archive = new Archive { Fails = true };
        using var services = Services(archive);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = Assert.IsType<GapReplayJob>(await jobs.EnqueueAsync(Date, "bank-nifty", default));
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        Assert.Empty(archive.Requested);
        clock.Now = clock.Now.AddHours(7);
        for (var i = 0; i < 4; i++) await worker.RunNextAsync(default);
        var failed = Assert.IsType<GapReplayJob>(await jobs.ReadAsync(job.Id, default));
        Assert.Equal("Failed", failed.Status);
        Assert.Equal(3, archive.Requested.Count);
        Assert.Null(failed.Report);
    }

    [Fact]
    public async Task PaperVerificationSurvivesMissingRequestAndIsNotDeduplicatedWithGapReplay()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var archive = new Archive();
        using var services = Services(archive);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var requestId = Guid.NewGuid();
        var paper = (await jobs.EnqueueAsync(Date, null, default, requestId, "paper-verification"))!;
        clock.Advance(TimeSpan.FromSeconds(1));
        var gap = (await jobs.EnqueueAsync(Date, null, default))!;
        Assert.NotEqual(gap.Id, paper.Id);
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        using var restarted = new HistoricalGapReplayJobs(clock, directory.FullName);
        var saved = (await restarted.ReadAsync(paper.Id, default))!;
        Assert.Equal("Completed", saved.Status);
        Assert.Equal("Not simulated: strict coverage incomplete", saved.ComparisonReport!.PaperFidelity!.Verdict);
        Assert.Equal(4, saved.ComparisonReport.PaperFidelity.PaperTrades);
        Assert.Null(saved.Report);
        Assert.Empty(archive.Requested);
        Assert.Equal(paper.Id, (await restarted.EnqueueAsync(Date, null, default, requestId, "paper-verification"))!.Id);
        Assert.Null(await restarted.EnqueueAsync(Date, null, default, requestId));
    }

    [Fact]
    public async Task CompletedComparisonBaselineSurvivesWorkerRestartWithoutAffectingOtherJobsOrMarkets()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var jobId = Guid.NewGuid();
        var result = new HistoricalGapAwareMarket("NIFTY", 4, 100, true, [], [], null, []);
        using (var jobs = new HistoricalGapReplayJobs(clock, directory.FullName))
            await jobs.SaveGapBaselineAsync(jobId, "nifty", new("data", "policy", result), default);
        using var restarted = new HistoricalGapReplayJobs(clock, directory.FullName);
        var checkpoint = Assert.IsType<HistoricalGapComparisonBaseline>(await restarted.ReadGapBaselineAsync(jobId, "nifty", default));
        Assert.Equal("data", checkpoint.DataFingerprint);
        Assert.Equal("policy", checkpoint.PolicyFingerprint);
        Assert.Equal("NIFTY", checkpoint.Result.Market);
        Assert.Equal(100, checkpoint.Result.FreshBookSamples);
        Assert.Null(await restarted.ReadGapBaselineAsync(jobId, "sensex", default));
        Assert.Null(await restarted.ReadGapBaselineAsync(Guid.NewGuid(), "nifty", default));
        Assert.Null(await restarted.ReadAsync(jobId, default));
    }

    [Fact]
    public async Task SlowArchiveDoesNotConsumeSimulationTime()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var archive = new Archive { OnRead = () => clock.Advance(TimeSpan.FromMinutes(9)),
            OnQuotes = () => clock.Advance(TimeSpan.FromMinutes(11)) };
        using var services = Services(archive);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = (await jobs.EnqueueAsync(Date, "bank-nifty", default))!;
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        await worker.RunNextAsync(default);
        var saved = (await jobs.ReadAsync(job.Id, default))!;
        Assert.Equal("Completed", saved.Status);
        Assert.Null(Assert.Single(saved.Report!.Markets).RunError);
        Assert.Single(archive.Requested);
    }

    [Fact]
    public async Task SimulationTimeoutKeepsOtherMarketsAndDoesNotRetryTheSameWork()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var archive = new Archive();
        using var services = Services(archive);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = (await jobs.EnqueueAsync(Date, null, default))!;
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        archive.OnQuotes = () => clock.Advance(TimeSpan.FromMinutes(31));
        await worker.RunNextAsync(default);
        archive.OnQuotes = null;
        await worker.RunNextAsync(default);
        await worker.RunNextAsync(default);
        var saved = (await jobs.ReadAsync(job.Id, default))!;
        Assert.Equal("Completed", saved.Status);
        Assert.Collection(saved.Report!.Markets, m => Assert.Null(m.RunError),
            m => Assert.Contains("simulation", m.RunError), m => Assert.Null(m.RunError));
        Assert.Equal(3, archive.Requested.Count);
    }

    [Fact]
    public async Task SimulationBudgetNeverRunsAcrossTheTradingBoundary()
    {
        var clock = new Clock(new(2026, 11, 13, 3, 18, 0, TimeSpan.Zero));
        var archive = new Archive { OnRead = () => clock.Advance(TimeSpan.FromMinutes(9)),
            OnQuotes = () => clock.Advance(TimeSpan.FromMinutes(3)) };
        using var services = Services(archive);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = (await jobs.EnqueueAsync(Date, "bank-nifty", default))!;
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        var saved = (await jobs.ReadAsync(job.Id, default))!;
        Assert.Equal("Queued", saved.Status);
        Assert.Equal(0, saved.Attempts);
        await worker.RunNextAsync(default);
        Assert.Single(archive.Requested);
    }

    [Fact]
    public async Task ComparisonStageTimeoutIsMeasuredRetriesAreBoundedAndRestartKeepsEvidence()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var paper = new IncompletePaper { BeforePreflight = () => clock.Advance(TimeSpan.FromMinutes(11)) };
        using var services = Services(new Archive(), paper);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = (await jobs.EnqueueAsync(Date, null, default, kind: "paper-verification"))!;
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        var queued = (await jobs.ReadAsync(job.Id, default))!;
        Assert.Equal("Queued", queued.Status);
        Assert.Contains("stage time limit", queued.Error);
        Assert.Equal(660000, Assert.Single(queued.StageTimings).ElapsedMs);
        using var restarted = new HistoricalGapReplayJobs(clock, directory.FullName);
        using var replacement = Worker(restarted, services, clock);
        await replacement.RunNextAsync(default);
        await replacement.RunNextAsync(default);
        await replacement.RunNextAsync(default);
        var failed = (await restarted.ReadAsync(job.Id, default))!;
        Assert.Equal("Failed", failed.Status);
        Assert.Equal(3, failed.Attempts);
        Assert.Equal(3, failed.StageTimings.Count);
        Assert.Null(failed.ComparisonReport);
    }

    [Fact]
    public async Task InvalidProvenanceFailsImmediatelyInsteadOfBurningAllRetryAttempts()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        using var services = Services(new Archive(), new IncompletePaper { BeforePreflight = () => throw new InvalidDataException("Invalid frozen evidence") });
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = (await jobs.EnqueueAsync(Date, null, default, kind: "paper-verification"))!;
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        await worker.RunNextAsync(default);
        var failed = (await jobs.ReadAsync(job.Id, default))!;
        Assert.Equal("Failed", failed.Status);
        Assert.Equal(1, failed.Attempts);
        Assert.Null(failed.ComparisonReport);
    }

    [Fact]
    public async Task TransientComparisonFailureAutomaticallyRecoversWithoutLosingTimingHistory()
    {
        var clock = new Clock(new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
        var failed = false;
        var paper = new IncompletePaper { BeforePreflight = () =>
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            if (!failed) { failed = true; throw new IOException("Temporary archive failure"); }
        } };
        using var services = Services(new Archive(), paper);
        using var jobs = new HistoricalGapReplayJobs(clock, directory.FullName);
        var job = (await jobs.EnqueueAsync(Date, null, default, kind: "paper-verification"))!;
        using var worker = Worker(jobs, services, clock);
        await worker.RunNextAsync(default);
        Assert.Equal("Queued", (await jobs.ReadAsync(job.Id, default))!.Status);
        await worker.RunNextAsync(default);
        var completed = (await jobs.ReadAsync(job.Id, default))!;
        Assert.Equal("Completed", completed.Status);
        Assert.Null(completed.Error);
        Assert.Equal(2, completed.StageTimings.Count);
        Assert.All(completed.StageTimings, x => Assert.Equal(2000, x.ElapsedMs));
    }

    private static ServiceProvider Services(Archive archive, IRecordedPaperSessionReader? paper = null) => new ServiceCollection()
        .AddSingleton<IHistoricalReplayArchiveReader>(archive).AddSingleton<IHistoricalPolicyBuildStore, NoBuilds>()
        .AddSingleton<IRecordedPaperSessionReader>(paper ?? new IncompletePaper()).AddScoped<HistoricalGapAwareReplayService>().BuildServiceProvider();
    private static HistoricalGapReplayWorker Worker(HistoricalGapReplayJobs jobs, ServiceProvider services, Clock clock) =>
        new(jobs, services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<HistoricalGapReplayWorker>.Instance);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private readonly List<ManualTimer> timers = [];
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan elapsed)
        {
            Now += elapsed;
            foreach (var timer in timers.ToArray()) timer.Fire();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            timers.Add(timer);
            return timer;
        }
        private sealed class ManualTimer(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.Now + dueTime;
                return true;
            }
            public void Fire()
            {
                if (due > clock.Now || due is null) return;
                due = null;
                callback(state);
            }
            public void Dispose() => clock.timers.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
    private sealed class Archive : IHistoricalReplayArchiveReader
    {
        public List<string> Requested { get; } = [];
        public CancellationTokenSource? Interrupt { get; set; }
        public bool Fails { get; init; }
        public Action? OnRead { get; init; }
        public Action? OnQuotes { get; set; }
        public async Task<HistoricalReplayArchiveSlice> ReadAsync(DateOnly date, string market, CancellationToken token)
        {
            Requested.Add(market);
            if (Interrupt is { } shutdown) { Interrupt = null; await shutdown.CancelAsync(); token.ThrowIfCancellationRequested(); }
            if (Fails) throw new IOException("Simulated unavailable archive");
            OnRead?.Invoke();
            var symbol = market.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
            var start = new DateTimeOffset(2026, 11, 12, 3, 45, 0, TimeSpan.Zero);
            return new(new(date, symbol, [], new QuoteScan(OnQuotes, symbol, start), start, start.AddMinutes(375)), null, null, [], []);
        }
    }

    private sealed class QuoteScan(Action? onRead, string symbol, DateTimeOffset start) : IHistoricalChronologicalQuotePath
    {
        public int Count => 1;
        public HistoricalReplayQuote this[int index] => index == 0 ? new(symbol, start, 100) : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<HistoricalReplayQuote> GetEnumerator() { onRead?.Invoke(); yield return this[0]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private sealed class NoBuilds : IHistoricalPolicyBuildStore
    {
        public Task<HistoricalPolicyBuild> CaptureCurrentAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<HistoricalPolicyBuild>> ListAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IHistoricalPolicyModuleFactory> LoadAsync(string buildId, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class IncompletePaper : IRecordedPaperSessionReader
    {
        public Action? BeforePreflight { get; init; }
        public Task<SessionPolicyReceipt?> ReceiptAsync(DateOnly date, CancellationToken token) => Task.FromResult<SessionPolicyReceipt?>(null);
        public Task<RecordedPaperSession> ReadTradesAsync(DateOnly date, CancellationToken token) => throw new NotSupportedException();
        public Task<PaperReplayPreflight> PreflightAsync(DateOnly date, CancellationToken token)
        {
            BeforePreflight?.Invoke();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new PaperReplayPreflight(null, "Recorder test gap", 4));
        }
    }
    public void Dispose() => directory.Delete(recursive: true);
}
