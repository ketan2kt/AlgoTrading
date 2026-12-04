using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.ContractTests;

public sealed class ReplayCaptureConcurrencyTests
{
    private static readonly string[] Markets = ["nifty", "sensex", "bank-nifty"];
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public async Task SlowJournalLaneCannotBlockOtherMarketsOrNativeInputsAndRecoveredTailsSeal(string blocked)
    {
        using var f = new Fixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var lease = await f.Recorder.EnterCaptureLaneAsync(blocked, "regular", limit.Token);
        var pending = f.CaptureAsync(blocked, "regular", 1, limit.Token);
        try
        {
            await Task.WhenAll(Markets.Where(x => x != blocked)
                .Select(x => f.CaptureAsync(x, "regular", 1, limit.Token))
                .Append(f.CaptureAsync(blocked, "market-data", 1, limit.Token))
                .Append(f.CaptureAsync(blocked, "positions", 1, limit.Token))).WaitAsync(limit.Token);
            Assert.False(pending.IsCompleted);
        }
        finally { await lease.DisposeAsync(); await pending; }
        f.Clock.At = f.Clock.At.AddHours(7);
        using var recovered = f.Recover();
        await recovered.SealReplayInputsAsync(limit.Token);
        var result = ReplayObservedInputReader.Audit(await f.FramesAsync());
        Assert.Equal(5, result.VerifiedObservations);
        Assert.Equal(0, result.UnsupportedObservations);
        Assert.True(result.SealedInputTails);
        Assert.DoesNotContain(result.Issues, x => x.Contains("chain", StringComparison.Ordinal) || x.Contains("seal is invalid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClosingWriterWaitsForActiveDurabilityAndStopsNewReadersOvertakingIt()
    {
        using var f = new Fixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var active = await f.Recorder.EnterCaptureLaneAsync("nifty", "regular", limit.Token);
        var closing = f.Recorder.EnterCaptureWriteAsync(limit.Token);
        var later = f.Recorder.EnterCaptureLaneAsync("sensex", "regular", limit.Token);
        Assert.False(closing.IsCompleted);
        Assert.False(later.IsCompleted);
        await active.DisposeAsync();
        await using (var writer = await closing.WaitAsync(limit.Token)) Assert.False(later.IsCompleted);
        await using var resumed = await later.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task CancelledClosingWriterReleasesAdmissionWithoutLosingActiveReaders()
    {
        using var f = new Fixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var active = await f.Recorder.EnterCaptureLaneAsync("nifty", "regular", limit.Token);
        using var cancel = new CancellationTokenSource();
        var closing = f.Recorder.EnterCaptureWriteAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closing);
        await using var other = await f.Recorder.EnterCaptureLaneAsync("sensex", "regular", limit.Token);
    }

    [Fact]
    public async Task ClosingSealUsesTheExclusiveSnapshotClockAfterWaitingForDurability()
    {
        using var f = new Fixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await f.CaptureAsync("nifty", "regular", 1, limit.Token);
        var active = await f.Recorder.EnterCaptureLaneAsync("sensex", "positions", limit.Token);
        f.Clock.At = f.Clock.At.AddHours(7);
        var closing = f.Recorder.SealReplayInputsAsync(limit.Token);
        Assert.False(closing.IsCompleted);
        f.Clock.At = f.Clock.At.AddSeconds(10);
        await active.DisposeAsync();
        await closing.WaitAsync(limit.Token);
        var seal = Assert.Single(await f.FramesAsync(), x => x.Series == "session-seal");
        Assert.Equal(f.Clock.At, seal.ObservedAtUtc);
        Assert.True(ReplayObservedInputReader.Audit(await f.FramesAsync()).SealedInputTails);
    }

    [Fact]
    public async Task CancelledQueuedReaderDoesNotLeakItsLaneOrTheClosingBarrier()
    {
        using var f = new Fixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closing = await f.Recorder.EnterCaptureWriteAsync(limit.Token);
        using var cancel = new CancellationTokenSource();
        var pending = f.Recorder.EnterCaptureLaneAsync("nifty", "regular", cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await closing.DisposeAsync();
        await using var resumed = await f.Recorder.EnterCaptureLaneAsync("nifty", "regular", limit.Token);
    }

    [Fact]
    public async Task ConcurrentCyclesRetainEveryExactReferencedRevisionAcrossAllThree()
    {
        using var f = new Fixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Task.WhenAll(Markets.SelectMany(market =>
            Enumerable.Range(0, 32).Select(i => f.CaptureAsync(market, "regular", i, limit.Token))));
        var result = ReplayObservedInputReader.Read(await f.FramesAsync(), decision =>
        {
            var input = JsonDocument.Parse(decision.Inputs["spot-session"].Single().Json);
            var evidence = JsonDocument.Parse(decision.Observation.EvidenceJson);
            Assert.Equal(evidence.RootElement.GetProperty("value").GetInt32(), input.RootElement.GetProperty("value").GetInt32());
            Assert.Equal(decision.Observation.Market, input.RootElement.GetProperty("market").GetString());
        });
        Assert.Equal(96, result.VerifiedObservations);
        Assert.Equal(0, result.UnsupportedObservations);
        Assert.Single(result.Issues); // Open session is deliberately not sealed.
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public async Task CancelledPersistenceStartsANewEpochRatherThanReusingAnUncertainSequence(string market)
    {
        using var f = new Fixture();
        await f.Recorder.RecordReplaySnapshotAsync(market, "regular", "spot-session", "Groww", new { value = 0 }, default);
        using var cancel = new CancellationTokenSource();
        var reads = 0;
        f.Clock.OnRead = () => { if (++reads == 2) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Recorder.RecordReplaySnapshotAsync(
            market, "regular", "spot-session", "Groww", new { value = 1 }, cancel.Token));
        f.Clock.OnRead = null;
        await f.CaptureAsync(market, "regular", 2, default);
        var frames = await f.FramesAsync();
        var inputs = frames.Where(x => x.Series == "spot-session").ToArray();
        Assert.Equal(2, inputs.Length);
        Assert.Equal(2, inputs.Select(x => x.Epoch).Distinct().Count());
        Assert.All(inputs, x => Assert.Equal(1, x.Sequence));
        Assert.Equal(0, ReplayObservedInputReader.Audit(frames).UnsupportedObservations);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("replay-write-isolation-").FullName;
        public Clock Clock { get; } = new();
        public TradingEngineEvidenceRecorder Recorder { get; }
        public Fixture() => Recorder = Recover();
        public TradingEngineEvidenceRecorder Recover() => new(new NoDatabase(), Clock,
            NullLogger<TradingEngineEvidenceRecorder>.Instance, new AnalysisEvidenceSpool(directory));
        public async Task CaptureAsync(string market, string engine, int value, CancellationToken token)
        {
            using var cycle = Recorder.BeginReplayCycle(market, engine, "entry", Clock.GetUtcNow());
            await Recorder.RecordReplaySnapshotAsync(market, engine, "spot-session", "Groww", new { market, value }, token);
            await Recorder.RecordReplayEventAsync(market, engine, "EntryDecision", "Observed", Clock.GetUtcNow(), new { value }, token);
        }
        public async Task<ReplayInputFrame[]> FramesAsync()
        {
            var frames = new List<ReplayInputFrame>();
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                var record = JsonSerializer.Deserialize<AnalysisEvidenceRecord>(await File.ReadAllTextAsync(path))!;
                frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(record.DetailsJson)!);
            }
            return frames.ToArray();
        }
        public void Dispose() { Recorder.Dispose(); Directory.Delete(directory, recursive: true); }
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset At { get; set; } = new(2026, 12, 4, 4, 0, 0, TimeSpan.Zero);
        public Action? OnRead { get; set; }
        public override DateTimeOffset GetUtcNow() { OnRead?.Invoke(); return At; }
    }
    private sealed class NoDatabase : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("Capture must not access the database.");
    }
}
