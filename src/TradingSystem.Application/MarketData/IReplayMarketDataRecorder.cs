using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.MarketData;

public interface IReplayMarketDataRecorder
{
    Task RecordNativeCandlesAsync(Instrument instrument, IReadOnlyList<Candle> candles, CancellationToken token);
}
