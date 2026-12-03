using System.IO.Compression;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class ReplayInputArchiveContractTests
{
    [Fact]
    public async Task BatchRetriesPreserveOneArchiveAndOnlyReplayFramesAreIncluded()
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-archive-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var at = new DateTimeOffset(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
            var frame = new ReplayInputTape().Prepare("nifty", "regular", "spot", "Groww", at,
                [new("candle", "{\"close\":100}")]);
            AnalysisEvidenceRecord[] rows = [new(Guid.NewGuid(), "Information", "ReplayInput.nifty.regular",
                "spot", at, JsonSerializer.Serialize(frame)), new(Guid.NewGuid(), "Information", "Unrelated",
                "Not a replay input", at, "{}")];
            var archive = new ReplayInputArchiveSpool(directory);
            await archive.AppendBatchAsync(rows, CancellationToken.None);
            await archive.AppendBatchAsync(rows, CancellationToken.None);
            var path = Assert.Single(Directory.EnumerateFiles(directory));
            Assert.True(ReplayBlobStorage.Allowed("inputs/" + Path.GetFileName(path)));
            await using var file = File.OpenRead(path);
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            var restored = JsonSerializer.Deserialize<ReplayInputFrame>((await reader.ReadLineAsync())!)!;
            Assert.Equal(frame.Hash, restored.Hash);
            Assert.Null(await reader.ReadLineAsync());
            var tape = new ReplayInputTape();
            tape.Apply(restored);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task FailedBatchRetainsAllRowsForAnIdempotentRetry()
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-batch-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var spool = new AnalysisEvidenceSpool(directory);
            for (var i = 0; i < 25; i++)
                await spool.AppendAsync(new(Guid.NewGuid(), "Information", "Test", "Test",
                    new DateTimeOffset(2026, 12, 3, 4, 0, i, TimeSpan.Zero), "{}"), CancellationToken.None);
            await Assert.ThrowsAsync<IOException>(() => spool.FlushBatchAsync((_, _) =>
                throw new IOException("Test unavailable"), CancellationToken.None));
            Assert.Equal(25, Directory.EnumerateFiles(directory).Count());
            await spool.FlushBatchAsync((batch, _) =>
            {
                Assert.Equal(25, batch.Count);
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.Empty(Directory.EnumerateFiles(directory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("inputs/2026-12-03-not-a-guid.ndjson.gz")]
    [InlineData("inputs/../credentials.json")]
    [InlineData("inputs/2026-12-03-11111111111111111111111111111111.ndjson.gz.pending")]
    public void ArchivePathRejectsArbitraryOrIncompleteFiles(string path) => Assert.False(ReplayBlobStorage.Allowed(path));
}
