using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class ReplayStudyQuoteCacheTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "replay-cache-test-" + Guid.NewGuid().ToString("N"));
    public ReplayStudyQuoteCacheTests() => Directory.CreateDirectory(root);
    private HistoricalReplayQuote[] Read(Func<HistoricalReplayQuote[]> load, string prefix = "NIFTY") =>
        ReplayStudyQuoteCache.Read(root, "2026-11-26", prefix, "NIFTY", null, load);
    private static HistoricalReplayQuote[] Quotes => [new("NIFTY26N2626000CE", DateTimeOffset.UnixEpoch, 100m)
        { BidPrice = 99m, OfferPrice = 101m, BidQuantity = 65, OfferQuantity = 130,
          Source = "UpstoxSnapshot", SourceAtUtc = DateTimeOffset.UnixEpoch,
          BackupLiquidityAtUtc = DateTimeOffset.UnixEpoch }];

    [Fact] public void WarmReadPreservesAllQuoteFieldsWithoutLoadingAgain()
    {
        var first = Read(() => Quotes);
        var second = Read(() => throw new InvalidOperationException("Should not parse again"));
        Assert.Equal(first, second);
    }

    [Fact] public void SourceContentChangeInvalidatesEvenAtSameLengthAndTimestamp()
    {
        var shard = Path.Combine(root, "2026-11-26-01.ndjson.gz");
        File.WriteAllText(shard, "one");
        var stamp = File.GetLastWriteTimeUtc(shard);
        Read(() => Quotes);
        File.WriteAllText(shard, "two"); File.SetLastWriteTimeUtc(shard, stamp);
        var calls = 0; Read(() => { calls++; return Quotes; }); Assert.Equal(1, calls);
    }

    [Fact] public void DifferentSelectorsCannotReuseWrongMarket()
    {
        Read(() => Quotes);
        var calls = 0; Read(() => { calls++; return []; }, "SENSEX"); Assert.Equal(1, calls);
    }

    [Fact] public void CorruptionRebuildsInsteadOfReturningChangedData()
    {
        Read(() => Quotes);
        File.WriteAllText(Directory.GetFiles(Path.Combine(root, ".replay-study-cache"), "*.json.gz").Single(), "bad");
        var calls = 0; Assert.Equal(Quotes, Read(() => { calls++; return Quotes; })); Assert.Equal(1, calls);
    }

    [Fact] public void FailedLoaderDoesNotLeaveAnApparentlyCompleteCache()
    {
        Assert.Throws<InvalidDataException>(() => Read(() => throw new InvalidDataException("Truncated source")));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, ".replay-study-cache")));
    }

    [Fact] public void ContractSubsetAndOrderingArePartOfCacheIdentity()
    {
        var first = new HashSet<string>(["NIFTY", "NIFTY26N2626000CE"]);
        var reordered = new HashSet<string>(["NIFTY26N2626000CE", "NIFTY"]);
        ReplayStudyQuoteCache.Read(root, "2026-11-26", "NIFTY", "NIFTY", first, () => Quotes);
        Assert.Equal(Quotes, ReplayStudyQuoteCache.Read(root, "2026-11-26", "NIFTY", "NIFTY", reordered,
            () => throw new InvalidOperationException("Order must not invalidate")));
        var calls = 0;
        ReplayStudyQuoteCache.Read(root, "2026-11-26", "NIFTY", "NIFTY", new HashSet<string>(["NIFTY"]),
            () => { calls++; return []; });
        Assert.Equal(1, calls);
    }

    [Fact] public void MissingChecksumRebuildsWithoutTrustingOrphanedCache()
    {
        Read(() => Quotes);
        File.Delete(Directory.GetFiles(Path.Combine(root, ".replay-study-cache"), "*.sha256").Single());
        var calls = 0;
        Assert.Equal(Quotes, Read(() => { calls++; return Quotes; }));
        Assert.Equal(1, calls);
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(root, ".replay-study-cache")), p => p.Contains(".pending"));
    }

    [Fact] public void NewlyArrivingShardInvalidatesWarmCache()
    {
        Read(() => Quotes);
        File.WriteAllText(Path.Combine(root, "2026-11-26-02.ndjson.gz"), "new shard");
        var calls = 0; Read(() => { calls++; return Quotes; }); Assert.Equal(1, calls);
    }

    [Fact] public void ConcurrentColdAndWarmReadsPublishCompleteIdenticalObservations()
    {
        Parallel.For(0, 12, _ => Assert.Equal(Quotes, Read(() => Quotes)));
        Assert.Equal(Quotes, Read(() => throw new InvalidOperationException("Expected complete cache")));
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(root, ".replay-study-cache")), p => p.Contains(".pending"));
    }

    [Fact] public void SourceChangingDuringLoadFailsWithoutPublishingCache()
    {
        Assert.Throws<IOException>(() => Read(() =>
        { File.WriteAllText(Path.Combine(root, "2026-11-26-02.ndjson.gz"), "new"); return Quotes; }));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, ".replay-study-cache")));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
