using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Diagnostics;

namespace TradingSystem.ContractTests;

public sealed class ReplayInputSpoolContractTests
{
    [Fact]
    public async Task AllThreeConcurrentDurableStreamsRetainTheirExactTailsAfterRestart()
    {
        var directory=Path.Combine(Path.GetTempPath(),"all-market-durable-input-"+Guid.NewGuid().ToString("N"));
        try
        {
            var at=new DateTimeOffset(2026,12,7,4,0,0,TimeSpan.Zero);
            var spool=new AnalysisEvidenceSpool(directory);
            var tailStore=new ReplayInputTailStore(Path.Combine(directory,"tails"));
            var writers=new Dictionary<string,ReplayInputTape>
                {["nifty"]=new(),["sensex"]=new(),["bank-nifty"]=new()};
            await Task.WhenAll(writers.Select(async pair=>
            {
                for(var i=1;i<=20;i++)
                {
                    var frame=pair.Value.Prepare(pair.Key,"regular","spot","Groww",at.AddSeconds(i),
                        [new("candle",JsonSerializer.Serialize(new {close=100m+i}))]);
                    await tailStore.SaveAsync(frame,CancellationToken.None);
                    await spool.AppendAsync(new(Guid.NewGuid(),"Information","ReplayInput."+pair.Key+".regular",
                        "spot",frame.ObservedAtUtc,JsonSerializer.Serialize(frame)),CancellationToken.None);
                    pair.Value.Apply(frame);
                }
            }));
            var restarted=new AnalysisEvidenceSpool(directory);
            await restarted.RecoverPendingAsync(CancellationToken.None);
            var tapes=writers.Keys.ToDictionary(m=>m,_=>new ReplayInputTape());
            var persisted=0;
            while(restarted.HasPending)
                await restarted.FlushAsync((row,_)=>
                {
                    var frame=JsonSerializer.Deserialize<ReplayInputFrame>(row.DetailsJson)!;
                    tapes[frame.Market].Apply(frame);persisted++;
                    return Task.CompletedTask;
                },CancellationToken.None);
            Assert.Equal(60,persisted);
            var tails=await new ReplayInputTailStore(Path.Combine(directory,"tails"))
                .ReadAsync(new(2026,12,7),CancellationToken.None);
            Assert.Equal(3,tails.Count);
            foreach(var pair in writers)
            {
                Assert.Equal(pair.Value.Head!.Hash,tapes[pair.Key].Head!.Hash);
                Assert.Equal(pair.Value.Head.Hash,tails.Single(t=>t.Market==pair.Key).Head.Hash);
                Assert.Equal("{\"close\":120}",tapes[pair.Key].Snapshot.Single().Json);
            }
        }
        finally {if(Directory.Exists(directory))Directory.Delete(directory,recursive:true);}
    }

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
