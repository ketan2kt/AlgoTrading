using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.ContractTests;

public sealed class HistoricalObservedInputPathContractTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("observed-input-path-").FullName;
    private static ReplayInputFrame Frame() => new ReplayInputTape().Prepare("nifty", "regular", "test", "System",
        new(2026, 12, 3, 4, 0, 0, TimeSpan.Zero), [new("input", "{\"price\":100}")]);

    [Fact]
    public async Task ContentAddressedJournalCanBeReadLazilyAndCopiedAcrossRunStores()
    {
        var frame = Frame();
        var first = await FileHistoricalObservedInputPath.FreezeAsync(root, [frame], CancellationToken.None);
        var again = await FileHistoricalObservedInputPath.FreezeAsync(root, [frame], CancellationToken.None);
        Assert.Equal(first.Reference, again.Reference);
        var target = Path.Combine(root, "copy");
        var copy = await FileHistoricalObservedInputPath.FreezeAsync(target, first, CancellationToken.None);
        File.Delete(Path.Combine(root, first.Reference.Id + ".inputs-manifest"));
        var restarted = await FileHistoricalObservedInputPath.OpenAsync(target, copy.Reference, CancellationToken.None);
        Assert.Equal(frame.Hash, Assert.Single(restarted).Hash);
        Assert.Empty(Directory.EnumerateFiles(root, "*.pending", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CorruptBytesAndFalseCountsCannotCertifyAReplay()
    {
        var path = await FileHistoricalObservedInputPath.FreezeAsync(root, [Frame()], CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(() => FileHistoricalObservedInputPath.OpenAsync(root, path.Reference with { Count = 2 }, CancellationToken.None));
        await File.AppendAllTextAsync(Path.Combine(root, path.Reference.Id + ".inputs-manifest"), "corrupt");
        await Assert.ThrowsAsync<InvalidDataException>(() => FileHistoricalObservedInputPath.OpenAsync(root, path.Reference, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => FileHistoricalObservedInputPath.OpenAsync(root, new("../outside", 1), CancellationToken.None));
    }

    [Fact]
    public async Task LegacyMonolithicJournalRemainsReadableAndCountChecked()
    {
        var frame = Frame();
        var bytes = System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(frame) + "\n");
        using var buffer = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(bytes);
        var compressed = buffer.ToArray();
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(compressed));
        await File.WriteAllBytesAsync(Path.Combine(root, id + ".inputs.gz"), compressed);
        var legacy = await FileHistoricalObservedInputPath.OpenAsync(root, new(id, 1), default);
        Assert.Equal(frame.Hash, Assert.Single(legacy).Hash);
        var falseCount = await FileHistoricalObservedInputPath.OpenAsync(root, new(id, 2), default);
        Assert.Throws<InvalidDataException>(() => falseCount.ToArray());
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
