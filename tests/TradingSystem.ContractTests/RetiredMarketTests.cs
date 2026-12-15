using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class RetiredMarketTests
{
    [Fact]
    public void OnlyActiveIndexesCanSubscribeScanOrGetAnOrderSize()
    {
        string[] active = ["nifty", "sensex"];
        Assert.Equal(active, TradingMarketCatalog.All.Where(m => m.ExecuteOptions).Select(m => m.Code));
        Assert.Equal(active, MarketWorkspaceRefreshQueue.Markets);
        Assert.Equal(active, UpstoxIndexStreamCodec.Markets.Values.Order());
        Assert.Equal(active, SwingOpportunityScanner.Markets.Select(m => m.ToLowerInvariant()));
        foreach (var symbol in new[] { "BANKNIFTY", "bank-nifty", "NIFTY BANK" })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => TradingMarketCatalog.Get(symbol));
            Assert.Throws<ArgumentOutOfRangeException>(() => TradingLotConfiguration.Default.ForMarket(symbol));
            Assert.Null(UpstoxReplayBackupCapture.IndexKey(symbol));
        }
        Assert.Null(PaperMarketDataGateway.Market("BANKNIFTY26DEC63500PE"));
        Assert.Null(PaperMarketDataGateway.Market("NSE-BANKNIFTY-29Dec26-63500-CE"));
    }
}
