using System.Text.Json;
using TradingSystem.Application.MarketData;

namespace TradingSystem.ContractTests;

public sealed class WorkspaceChartReceiptTests
{
    [Fact]
    public void EntryOnlyReceiptsRemainBackwardCompatible()
    {
        var entry = new WorkspaceChartEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "25000CE", "CE", 120m);
        var copy = JsonSerializer.Deserialize<WorkspaceChartEntry>(JsonSerializer.Serialize(entry))!;
        Assert.Equal(entry, copy);
        Assert.Null(copy.ExitTimeUtc);
        Assert.Null(copy.ExitPrice);
    }

    [Theory]
    [InlineData("25000CE", "CE")]
    [InlineData("62000PE", "PE")]
    [InlineData("82000CE", "CE")]
    public void HistoricalChartReceiptPreservesActualFinalExit(string contract, string side)
    {
        var at = new DateTimeOffset(2026, 11, 30, 4, 0, 0, TimeSpan.Zero);
        var receipt = new WorkspaceChartEntry(Guid.NewGuid(), at, contract, side, 120.15m, at.AddMinutes(7), 135.25m);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(receipt, options);
        Assert.Contains("\"exitTimeUtc\":", json);
        Assert.Contains("\"exitPrice\":135.25", json);
        Assert.Equal(receipt, JsonSerializer.Deserialize<WorkspaceChartEntry>(json, options));
    }
}
