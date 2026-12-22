using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.ContractTests;

public sealed class TradingLotConfigurationContractTests
{
    [Theory]
    [InlineData("{", 0, 0)]
    [InlineData("null", 0, 0)]
    [InlineData("{}", 0, 0)]
    [InlineData("{\"NiftyLots\":1}", 1, 0)]
    [InlineData("{\"NiftyLots\":51,\"SensexLots\":2}", 0, 2)]
    [InlineData("{\"NiftyLots\":\"abc\",\"SensexLots\":2}", 0, 2)]
    [InlineData("{\"NiftyLots\":3,\"SensexLots\":0}", 3, 0)]
    [InlineData("{\"NiftyLots\":1,\"SensexLots\":50}", 1, 50)]
    public void DamagedSettingsNeverAuthorizeDefaultLots(string json, int nifty, int sensex)
    {
        var config = EfTradingLotConfigurationService.ReadStored(json, DateTimeOffset.UnixEpoch);
        Assert.Equal(DateTimeOffset.UnixEpoch, config.UpdatedAtUtc);
        foreach (var (market, expected) in new[] { ("nifty", nifty), ("sensex", sensex) })
        {
            if (expected == 0) Assert.Throws<InvalidDataException>(() => config.ForMarket(market));
            else Assert.Equal(expected, config.ForMarket(market));
        }
    }

    [Fact]
    public void UnsupportedMarketsCannotReuseAnotherIndexLots()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TradingLotConfiguration.Default.ForMarket("unsupported"));
        var properties = typeof(TradingLotConfiguration).GetProperties()
            .Where(property => property.Name.EndsWith("Lots", StringComparison.Ordinal))
            .Select(property => property.Name).OrderBy(name => name);
        Assert.Equal(["NiftyLots", "SensexLots"], properties);
    }

    [Fact]
    public void DefaultsBothMarketsToTenLots()
    {
        Assert.Equal(10, TradingLotConfiguration.Default.NiftyLots);
        Assert.Equal(10, TradingLotConfiguration.Default.SensexLots);
    }

    [Theory]
    [InlineData("nifty", 12)]
    [InlineData("sensex", 17)]
    [InlineData("SENSEX", 17)]
    public void ResolvesMarketSpecificLots(string market, int expected)
    {
        var configuration = new TradingLotConfiguration(12, 17);

        Assert.Equal(expected, configuration.ForMarket(market));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(10, true)]
    [InlineData(50, true)]
    [InlineData(51, false)]
    public void EnforcesSupportedLotRange(int lots, bool expected) =>
        Assert.Equal(expected, TradingLotConfiguration.IsValid(lots));
}
