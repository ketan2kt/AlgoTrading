using System.Diagnostics;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Execution;
using Xunit.Abstractions;

namespace TradingSystem.ContractTests;

public sealed class ReplayCapacityRecoveryContractTests(ITestOutputHelper output) : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("replay-capacity-").FullName;
    private static readonly DateTimeOffset At = new(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    [Trait("Category", "ReplayCapacity")]
    public async Task OversizedMarketJournalStreamsPastOldFrameAndByteLimits(string market)
    {
        const int count = 105001;
        var watch = Stopwatch.StartNew();
        string? tail = null;
        long expanded = 0;
        var peakHeap = 0L;
        var path = await FileHistoricalObservedInputPath.FreezeAsync(root, Frames(), default);
        Assert.Equal(2, path.Reference.Format);
        Assert.Equal(count, path.Count);
        Assert.True(expanded > 256L * 1024 * 1024);
        Assert.True(Directory.GetFiles(root, "*.input-chunk.gz").Length > 50);
        var frozenMs = watch.ElapsedMilliseconds;
        var reopened = await FileHistoricalObservedInputPath.OpenAsync(root, path.Reference, default);
        Assert.Equal(tail, reopened[count - 1].Hash);
        Assert.Equal(1, reopened[0].Sequence);
        Assert.Equal(count / 2 + 1, reopened[count / 2].Sequence);
        var audit = ReplayObservedInputReader.Read(reopened, _ => Assert.Fail("Fixture has no decision events."));
        Assert.DoesNotContain(audit.Issues, x => x.Contains("checksum", StringComparison.Ordinal) || x.Contains("chain", StringComparison.Ordinal));
        Assert.False(audit.CompleteInputJournal); // A stress tape is not a trading session.
        Assert.Empty(Directory.GetFiles(root, "*.pending"));
        output.WriteLine($"{market}: {count:N0} frames, {expanded / 1048576d:F1} MiB expanded; freeze {frozenMs} ms, total {watch.ElapsedMilliseconds} ms; sampled managed heap {peakHeap / 1048576d:F1} MiB.");

        async IAsyncEnumerable<ReplayInputFrame> Frames()
        {
            var tape = new ReplayInputTape();
            var padding = new string('x', 2800);
            for (var i = 0; i < count; i++)
            {
                var frame = tape.Prepare(market, "regular", "stress", "Groww", At.AddMilliseconds(i),
                    [new("quote", JsonSerializer.Serialize(new { price = i, padding }))]);
                tape.Apply(frame);
                tail = frame.Hash;
                expanded += JsonSerializer.SerializeToUtf8Bytes(frame).Length + 1;
                if (i % 1000 == 0) peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(false));
                yield return frame;
            }
            await Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public async Task CancelledWriterCanRetryAndCopiedChunksSurviveRestart(string market)
    {
        var frames = Frames(market, 5000);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileHistoricalObservedInputPath.FreezeAsync(root, Interrupted(), cancel.Token));
        Assert.Empty(Directory.GetFiles(root, "*.inputs-manifest"));
        Assert.Empty(Directory.GetFiles(root, "*.pending"));
        var path = await FileHistoricalObservedInputPath.FreezeAsync(root, FileHistoricalObservedInputPath.EnumerateAsync(frames, default), default);
        var copyRoot = Path.Combine(root, "copy");
        var copy = await FileHistoricalObservedInputPath.FreezeAsync(copyRoot, path, default);
        var restarted = await FileHistoricalObservedInputPath.OpenAsync(copyRoot, copy.Reference, default);
        Assert.Equal(frames.Select(x => x.Hash), restarted.Select(x => x.Hash));
        Assert.Equal(frames[2001].Hash, restarted[2001].Hash);
        await Assert.ThrowsAsync<InvalidDataException>(() => FileHistoricalObservedInputPath.OpenAsync(copyRoot, copy.Reference with { Count = 1 }, default));
        var chunk = Directory.GetFiles(copyRoot, "*.input-chunk.gz")[0];
        await File.AppendAllTextAsync(chunk, "tampered");
        var corrupted = await FileHistoricalObservedInputPath.OpenAsync(copyRoot, copy.Reference, default);
        Assert.Throws<InvalidDataException>(() => corrupted.ToArray());
        File.Delete(chunk);
        await Assert.ThrowsAsync<InvalidDataException>(() => FileHistoricalObservedInputPath.OpenAsync(copyRoot, copy.Reference, default));

        async IAsyncEnumerable<ReplayInputFrame> Interrupted()
        {
            for (var i = 0; i < frames.Length; i++)
            {
                if (i == 3000) await cancel.CancelAsync();
                yield return frames[i];
            }
        }
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    [InlineData("bank-nifty")]
    public async Task ChunkIndexPreservesReorderedDuplicateDecisionsAndOlderSnapshots(string market)
    {
        var inputs = new ReplayInputTape();
        var decisions = new ReplayInputTape();
        var frames = new List<ReplayInputFrame>();
        var heads = new List<ReplayInputFrame>();
        for (var i = 0; i < 2400; i++)
        {
            var frame = inputs.Prepare(market, "regular", "quote", "Groww", At.AddMilliseconds(i), [new("ltp", i.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
            inputs.Apply(frame); frames.Add(frame); heads.Add(frame);
            var head = heads[i % 2 == 0 ? i : Math.Max(0, i - 100)];
            var observation = new ReplayDecisionObservation(Guid.NewGuid(), market, "regular", "entry", At,
                At.AddMilliseconds(i), At, "EntryDecision", "Audit only", "{}",
                [new(head.Series, head.Epoch, head.Sequence, head.Hash, head.Source, head.ObservedAtUtc)], []);
            var decision = decisions.Prepare(market, "regular", "decision-events", "System", At.AddMilliseconds(i),
                [new("observation", JsonSerializer.Serialize(observation))]);
            decisions.Apply(decision); frames.Add(decision);
        }
        frames.Reverse();
        frames.AddRange(frames.Take(5).ToArray());
        var direct = new List<string>();
        var before = ReplayObservedInputReader.Read(frames, x => direct.Add(x.Inputs["quote"].Single().Json));
        var path = await FileHistoricalObservedInputPath.FreezeAsync(root, frames, default);
        var actual = new List<string>();
        var after = ReplayObservedInputReader.Read(path, x => actual.Add(x.Inputs["quote"].Single().Json));
        var audit = ReplayObservedInputReader.Audit(path);
        Assert.Equal(after.VerifiedObservations, audit.VerifiedObservations);
        Assert.Equal(after.UnsupportedObservations, audit.UnsupportedObservations);
        Assert.Equal(after.Issues, audit.Issues);
        Assert.Equal(2400, after.VerifiedObservations);
        Assert.Equal(before.Issues, after.Issues);
        Assert.Equal(direct, actual);
        Assert.Equal(0, after.UnsupportedObservations);
    }

    [Theory]
    [InlineData("nifty", "NIFTY")]
    [InlineData("sensex", "SENSEX")]
    [InlineData("bank-nifty", "BANKNIFTY")]
    public async Task PrivateInputCheckpointRestoresFrozenPathsWithoutPublishingPartialReports(string market, string symbol)
    {
        var frames = Frames(market, 20);
        var session = new HistoricalReplaySessionData(new(2026, 12, 3), symbol, [], [new("OPT", At, 100)], At, At.AddHours(6))
        { ObservedInputFrames = frames };
        var slice = new HistoricalReplayArchiveSlice(session, null, null, [], []);
        var store = new FileHistoricalReplayInputCheckpointStore(root);
        await store.SaveAsync("job-1|settings-a|" + market, slice, default);
        var restarted = new FileHistoricalReplayInputCheckpointStore(root);
        var read = await restarted.ReadAsync("job-1|settings-a|" + market, default);
        Assert.NotNull(read);
        Assert.Equal(symbol, read.Session.IndexSymbol);
        Assert.Equal(frames.Select(x => x.Hash), read.Session.ObservedInputFrames.Select(x => x.Hash));
        Assert.Equal(100, Assert.Single(read.Session.Quotes).LastPrice);
        Assert.Null(await restarted.ReadAsync("job-2|settings-a|" + market, default));
        Assert.Null(await restarted.ReadAsync("job-1|settings-b|" + market, default));
        Assert.Empty(Directory.GetFiles(root, "*.summary.json"));
        Assert.Empty(Directory.GetFiles(root, "*.pending", SearchOption.AllDirectories));
        await File.AppendAllTextAsync(Directory.GetFiles(root, "*.checkpoint.gz")[0], "bad");
        await Assert.ThrowsAsync<InvalidDataException>(() => restarted.ReadAsync("job-1|settings-a|" + market, default));
    }

    private static ReplayInputFrame[] Frames(string market, int count)
    {
        var tape = new ReplayInputTape();
        return Enumerable.Range(0, count).Select(i =>
        {
            var frame = tape.Prepare(market, "regular", "quote", "Groww", At.AddMilliseconds(i), [new("ltp", i.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
            tape.Apply(frame);
            return frame;
        }).ToArray();
    }
    public void Dispose() => Directory.Delete(root, recursive: true);
}
