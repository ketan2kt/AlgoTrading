using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.ContractTests;

public sealed class ReplayInputSpoolContractTests
{
    [Fact]
    public async Task DurableInputSurvivesRecorderReconstructionAndReplaysExactly()
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-input-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var at = new DateTimeOffset(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
            var capture = new ReplayInputTape();
            var first = capture.Prepare("nifty", "regular", "spot", "Groww", at,
                [new ReplayInputValue("candle", "{\"close\":100.25}")]);
            await new AnalysisEvidenceSpool(directory).AppendAsync(new AnalysisEvidenceRecord(
                Guid.NewGuid(), "Information", "ReplayInput.nifty.regular", "spot", at,
                JsonSerializer.Serialize(first)), CancellationToken.None);
            var replay = new ReplayInputTape();
            await new AnalysisEvidenceSpool(directory).RecoverPendingAsync(CancellationToken.None);
            await new AnalysisEvidenceSpool(directory).FlushAsync((row, _) =>
            {
                replay.Apply(JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!);
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.Equal("{\"close\":100.25}", replay.Snapshot.Single().Json);
            Assert.Empty(Directory.EnumerateFiles(directory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task FailedDatabaseInsertLeavesDurableInputAvailableForRetry()
    {
        var directory = Path.Combine(Path.GetTempPath(), "replay-input-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var at = new DateTimeOffset(2026, 12, 3, 4, 0, 0, TimeSpan.Zero);
            var row = new AnalysisEvidenceRecord(Guid.NewGuid(), "Information", "ReplayInput.nifty.regular",
                "spot", at, "{}");
            var spool = new AnalysisEvidenceSpool(directory);
            await spool.AppendAsync(row, CancellationToken.None);
            await Assert.ThrowsAsync<IOException>(() => spool.FlushAsync((_, _) =>
                throw new IOException("Test database unavailable"), CancellationToken.None));
            Assert.Single(Directory.EnumerateFiles(directory, "*.json"));
            var persisted = 0;
            await new AnalysisEvidenceSpool(directory).FlushAsync((retry, _) =>
            {
                Assert.Equal(row.Id, retry.Id);
                persisted++;
                return Task.CompletedTask;
            }, CancellationToken.None);
            Assert.Equal(1, persisted);
            Assert.Empty(Directory.EnumerateFiles(directory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
