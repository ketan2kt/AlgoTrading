using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.MarketData;

public interface IReplayMarketDataRecorder
{
    Task RecordNativeCandlesAsync(Instrument instrument, IReadOnlyList<Candle> candles, CancellationToken token);
    bool RequiresNativeCheckpoint(Instrument instrument, string source, int intervalSeconds);
    Task RecordNativeCheckpointAsync(Instrument instrument, IReadOnlyList<Candle> candles, CancellationToken token);
}
