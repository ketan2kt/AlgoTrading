using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Domain.Trading;

namespace TradingSystem.ContractTests;

public sealed class ReplayCycleCaptureContractTests
{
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

    private sealed class NoDatabase : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("Capture must not access the database synchronously.");
    }
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
    }
}
