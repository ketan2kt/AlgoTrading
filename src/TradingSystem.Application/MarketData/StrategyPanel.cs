using TradingSystem.Application.Diagnostics;

namespace TradingSystem.Application.MarketData;

public sealed record StrategyStanding(string Id, int Trades, int Wins, decimal Net, decimal Drawdown);
public sealed record StrategyBoard(int Sessions, DateTimeOffset AsOfUtc, StrategyStanding[] Rows);

public interface IStrategyPanelReader
{
    Task<StrategyBoard> BoardAsync(string market, CancellationToken token);
    Task<DailyShadowExecution[]> EntriesAsync(string market, CancellationToken token);
}
