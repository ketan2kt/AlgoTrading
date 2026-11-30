using TradingSystem.Application.Execution;

namespace TradingSystem.ContractTests;

public sealed class TradingLotConfigurationContractTests
{
    [Fact]
    public void UnsupportedMarketsCannotReuseAnotherIndexLots()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TradingLotConfiguration.Default.ForMarket("unsupported"));
        var properties = typeof(TradingLotConfiguration).GetProperties()
            .Where(property => property.Name.EndsWith("Lots", StringComparison.Ordinal))
            .Select(property => property.Name).OrderBy(name => name);
        Assert.Equal(["BankNiftyLots", "NiftyLots", "SensexLots"], properties);
    }

    [Fact]
    public void DefaultsAllThreeMarketsToTenLots()
    {
        Assert.Equal(10, TradingLotConfiguration.Default.NiftyLots);
        Assert.Equal(10, TradingLotConfiguration.Default.SensexLots);
        Assert.Equal(10, TradingLotConfiguration.Default.BankNiftyLots);
    }

    [Theory]
    [InlineData("nifty", 12)]
    [InlineData("sensex", 17)]
    [InlineData("SENSEX", 17)]
    [InlineData("bank-nifty", 19)]
    public void ResolvesMarketSpecificLots(string market, int expected)
    {
        var configuration = new TradingLotConfiguration(12, 17, null, 19);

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
