using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Domain.Trading;

namespace TradingSystem.ContractTests;

public sealed class ReplayCycleCaptureContractTests
{
    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public async Task IdenticalInputFastPathPreservesHeartbeatRevisionsAndProviderSwitches(string market)
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-fast-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var spool = new AnalysisEvidenceSpool(directory);
            var clock = new Clock();
            using var recorder = new TradingEngineEvidenceRecorder(new NoDatabase(), clock,
                NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
            var start = clock.Now;
            await recorder.RecordReplaySnapshotAsync(market, "regular", "spot", "Groww", new { price = 100 }, default);
            for (var seconds = 1; seconds < 60; seconds++)
            {
                clock.Now = start.AddSeconds(seconds);
                await recorder.RecordReplaySnapshotAsync(market, "regular", "spot", "Groww", new { price = 100 }, default);
            }
            clock.Now = start.AddMinutes(1);
            await recorder.RecordReplaySnapshotAsync(market, "regular", "spot", "Groww", new { price = 100 }, default);
            clock.Now = start.AddSeconds(61);
            await recorder.RecordReplaySnapshotAsync(market, "regular", "spot", "Groww", new { price = 101 }, default);
            clock.Now = start.AddSeconds(62);
            await recorder.RecordReplaySnapshotAsync(market, "regular", "spot", "Upstox", new { price = 101 }, default);
            var frames = new List<ReplayInputFrame>();
            await spool.FlushAsync((row, _) =>
            {
                frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!);
                return Task.CompletedTask;
            }, default);
            frames = frames.OrderBy(f => f.Sequence).ToList();
            Assert.Equal(4, frames.Count);
            Assert.Empty(frames[1].Upserts);
            Assert.Equal(start.AddMinutes(1), frames[1].ObservedAtUtc);
            Assert.Single(frames[2].Upserts);
            Assert.Equal("Upstox", frames[3].Source);
            var tape = new ReplayInputTape();
            foreach (var frame in frames) tape.Apply(frame);
            Assert.Equal(101, JsonDocument.Parse(tape.Snapshot.Single().Json).RootElement.GetProperty("price").GetInt32());
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task ParallelMarketCyclesLinkOnlyTheirOwnDurableInputs()
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-cycle-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var spool = new AnalysisEvidenceSpool(directory);
            var clock = new Clock();
            using var recorder = new TradingEngineEvidenceRecorder(new NoDatabase(), clock,
                NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
            async Task Capture(string market)
            {
                using var cycle = recorder.BeginReplayCycle(market, "regular", "entry", clock.GetUtcNow());
                await Task.Yield();
                await recorder.RecordReplayConfigurationAsync(market, "regular", new { lots = 1, market }, CancellationToken.None);
                await recorder.RecordReplayEventAsync(market, "regular", "EntryDecision", "Observed",
                    clock.GetUtcNow(), new { market }, CancellationToken.None);
            }
            await Task.WhenAll(Capture("nifty"), Capture("sensex"), Capture("bank-nifty"));
            var frames = new List<ReplayInputFrame>();
            await spool.FlushAsync((row, _) =>
            {
                frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!);
                return Task.CompletedTask;
            }, CancellationToken.None);
            var cycles = new HashSet<Guid>();
            var result = ReplayObservedInputReader.Read(frames, observation =>
            {
                cycles.Add(observation.Observation.CycleId);
                var configuration = JsonDocument.Parse(observation.Inputs["configuration"].Single().Json);
                Assert.Equal(observation.Observation.Market, configuration.RootElement.GetProperty("market").GetString());
            });
            Assert.Equal(3, cycles.Count);
            Assert.Equal(3, result.VerifiedObservations);
            Assert.Equal(0, result.UnsupportedObservations);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("NIFTY", "nifty")]
    [InlineData("SENSEX", "sensex")]
    [InlineData("BANKNIFTY", "bank-nifty")]
    public async Task NativeCandlesKeepEarlierRowsWhileTheEntryEngineIsBusy(string symbol, string market)
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-native-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var spool = new AnalysisEvidenceSpool(directory);
            var clock = new Clock();
            using var recorder = new TradingEngineEvidenceRecorder(new NoDatabase(), clock,
                NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
            var instrument = new Instrument(Guid.NewGuid(), "NSE", symbol, InstrumentSegment.Cash,
                InstrumentType.Index, clock.GetUtcNow());
            Candle Make(int minute) => new(Guid.NewGuid(), instrument.Id, clock.GetUtcNow().AddMinutes(minute),
                60, 100, 102, 99, 101, 1000, "Upstox");
            Assert.True(recorder.RequiresNativeCheckpoint(instrument, "Upstox", 60));
            await recorder.RecordNativeCheckpointAsync(instrument, [Make(-2)], CancellationToken.None);
            Assert.False(recorder.RequiresNativeCheckpoint(instrument, "Upstox", 60));
            Assert.True(recorder.RequiresNativeCheckpoint(instrument, "Groww", 60));
            await recorder.RecordNativeCandlesAsync(instrument, [Make(-1)], CancellationToken.None);
            var frames = new List<ReplayInputFrame>();
            await spool.FlushAsync((row, _) =>
            {
                frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!);
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.Equal(2, frames.Count);
            var tape = new ReplayInputTape();
            foreach (var frame in frames.OrderBy(x => x.Sequence))
            {
                Assert.Equal(market, frame.Market);
                Assert.Equal("market-data", frame.Engine);
                Assert.Equal("Upstox", frame.Source);
                Assert.Empty(frame.Removed);
                tape.Apply(frame);
            }
            Assert.Equal(2, tape.Snapshot.Count);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task NativeIntervalsHaveIndependentCheckpointsAndStateLimits()
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-interval-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var spool = new AnalysisEvidenceSpool(directory);
            var clock = new Clock();
            using var recorder = new TradingEngineEvidenceRecorder(new NoDatabase(), clock,
                NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
            var instrument = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash,
                InstrumentType.Index, clock.GetUtcNow());
            Candle Make(int interval) => new(Guid.NewGuid(), instrument.Id, clock.GetUtcNow().AddMinutes(-5),
                interval, 100, 102, 99, 101, 1000, "Upstox");
            await recorder.RecordNativeCheckpointAsync(instrument, [Make(60), Make(300)], CancellationToken.None);
            Assert.False(recorder.RequiresNativeCheckpoint(instrument, "Upstox", 60));
            Assert.False(recorder.RequiresNativeCheckpoint(instrument, "Upstox", 300));
            var frames = new List<ReplayInputFrame>();
            await spool.FlushAsync((row, _) =>
            {
                frames.Add(JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!);
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.Equal(2, frames.Count);
            Assert.Equal(2, frames.Select(x => x.Series).Distinct(StringComparer.Ordinal).Count());
            Assert.All(frames, frame =>
            {
                var tape = new ReplayInputTape();
                tape.Apply(frame);
                Assert.Single(tape.Snapshot);
            });
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public async Task RestartSealsSurvivingOldEpochsWithoutWaivingMissingFrames(string market)
    {
        var directory = Directory.CreateTempSubdirectory("replay-tail-recovery-").FullName;
        try
        {
            var spool = new AnalysisEvidenceSpool(directory);
            var clock = new MovingClock();
            async Task Capture()
            {
                using var recorder = new TradingEngineEvidenceRecorder(new NoDatabase(), clock,
                    NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
                using var cycle = recorder.BeginReplayCycle(market, "regular", "entry", clock.GetUtcNow());
                await recorder.RecordReplayConfigurationAsync(market, "regular", new { lots = 1 }, CancellationToken.None);
                await recorder.RecordReplayEventAsync(market, "regular", "CycleCompleted", "Observed", clock.GetUtcNow(), new { }, CancellationToken.None);
            }
            await Capture();
            clock.At = clock.At.AddSeconds(5);
            await Capture(); // new recorder instance, same durable volume
            clock.At = new(2026, 12, 4, 10, 10, 0, TimeSpan.Zero);
            using var recovered = new TradingEngineEvidenceRecorder(new NoDatabase(), clock,
                NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
            await recovered.SealReplayInputsAsync(CancellationToken.None);
            var frames = new List<ReplayInputFrame>();
            await spool.FlushBatchAsync((rows, _) =>
            {
                frames.AddRange(rows.Select(row => JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!));
                return Task.CompletedTask;
            }, CancellationToken.None);
            var audited = ReplayObservedInputReader.Read(frames, _ => { });
            Assert.True(audited.SealedInputTails);
            Assert.Equal(2, audited.VerifiedObservations);
            Assert.False(audited.CompleteInputJournal); // deliberately short sample, not a full-day claim
            var seal = JsonSerializer.Deserialize<ReplayInputSessionSeal>(Assert.Single(frames, x => x.Series == "session-seal").Upserts.Single().Json)!;
            Assert.Equal(4, seal.Heads.Count);

            // A proposed tail whose frame did not reach durable storage cannot
            // certify the old complete tail after a failed append/restart.
            var missing = new ReplayInputTape().Prepare(market, "regular", "missing-frame", "Groww", clock.At.AddMinutes(-10), []);
            await new ReplayInputTailStore(Path.Combine(directory, "input-tails")).SaveAsync(missing, CancellationToken.None);
            await recovered.SealReplayInputsAsync(CancellationToken.None);
            await spool.FlushBatchAsync((rows, _) =>
            {
                frames.AddRange(rows.Select(row => JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!));
                return Task.CompletedTask;
            }, CancellationToken.None);
            var invalid = ReplayObservedInputReader.Read(frames, _ => { });
            Assert.False(invalid.CompleteInputJournal);
            Assert.Contains(invalid.Issues, x => x.Contains("seal is invalid", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("nifty", "NIFTY")]
    [InlineData("sensex", "SENSEX")]
    [InlineData("bank-nifty", "BANKNIFTY")]
    public async Task CapturedExecutionClocksKeepTheirSymbolAndOriginalPolicyTime(string market, string index)
    {
        var directory = Directory.CreateTempSubdirectory("replay-execution-clocks-").FullName;
        try
        {
            var spool = new AnalysisEvidenceSpool(directory);
            var clock = new MovingClock();
            var policyAt = clock.At.AddSeconds(-1);
            using var recorder = new TradingEngineEvidenceRecorder(new NoDatabase(), clock,
                NullLogger<TradingEngineEvidenceRecorder>.Instance, spool);
            using var cycle = recorder.BeginReplayCycle(market, "regular", "entry", policyAt);
            await recorder.RecordReplaySnapshotAsync(market, "regular", "underlying-observation", "Groww",
                new { engineAtUtc = policyAt, fresh = true, price = 100m, receivedAtUtc = policyAt, sourceAtUtc = policyAt }, CancellationToken.None);
            await recorder.RecordReplaySnapshotAsync(market, "regular", "entry-option-quote", "Groww",
                new { TradingSymbol = index + "100CE", quote = new TradingSystem.Application.Broker.GrowwQuote(100, null, 99, 100, 101, 100, null, null, null) }, CancellationToken.None);
            var entryAt = clock.At;
            await recorder.RecordCurrentReplayExecutionClockAsync("Entry", entryAt, CancellationToken.None);
            clock.At = clock.At.AddMilliseconds(150);
            await recorder.RecordReplaySnapshotAsync(market, "regular", "management-option-quote", "Groww",
                new { TradingSymbol = index + "200PE", quote = new TradingSystem.Application.Broker.GrowwQuote(100, null, 99, 100, 101, 100, null, null, null) }, CancellationToken.None);
            await recorder.RecordCurrentReplayExecutionClockAsync("Exit", clock.At, CancellationToken.None);
            var frames = new List<ReplayInputFrame>();
            await spool.FlushBatchAsync((rows, _) =>
            {
                frames.AddRange(rows.Select(row => JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!));
                return Task.CompletedTask;
            }, CancellationToken.None);
            var timeline = HistoricalObservedInputTimeline.Build(frames, index, null);
            Assert.Equal(2, timeline.Evaluations.Count);
            Assert.All(timeline.Evaluations, x =>
            {
                Assert.Equal(policyAt, x.PolicyAtUtc);
                Assert.True(x.RequireExecutionClocks);
                var entry = Assert.Single(x.ExecutionClocks, y => y.Kind == "Entry");
                Assert.Equal(index + "100CE", entry.Symbol);
                Assert.Equal(entryAt, entry.AtUtc);
            });
            Assert.Equal(index + "200PE", Assert.Single(timeline.Evaluations[^1].ExecutionClocks, x => x.Kind == "Exit").Symbol);
            Assert.All(frames, x => Assert.NotNull(x.PolicyBuildId));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset At { get; set; } = new(2026, 12, 4, 4, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class NoDatabase : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("Capture must not access the database synchronously.");
    }
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
