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
        File.Delete(Path.Combine(root, first.Reference.Id + ".inputs.gz"));
        var restarted = await FileHistoricalObservedInputPath.OpenAsync(target, copy.Reference, CancellationToken.None);
        Assert.Equal(frame.Hash, Assert.Single(restarted).Hash);
        Assert.Empty(Directory.EnumerateFiles(root, "*.pending", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CorruptBytesAndFalseCountsCannotCertifyAReplay()
    {
        var path = await FileHistoricalObservedInputPath.FreezeAsync(root, [Frame()], CancellationToken.None);
        var falseCount = await FileHistoricalObservedInputPath.OpenAsync(root, path.Reference with { Count = 2 }, CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => falseCount.ToArray());
        await File.AppendAllTextAsync(Path.Combine(root, path.Reference.Id + ".inputs.gz"), "corrupt");
        await Assert.ThrowsAsync<InvalidDataException>(() => FileHistoricalObservedInputPath.OpenAsync(root, path.Reference, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => FileHistoricalObservedInputPath.OpenAsync(root, new("../outside", 1), CancellationToken.None));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
