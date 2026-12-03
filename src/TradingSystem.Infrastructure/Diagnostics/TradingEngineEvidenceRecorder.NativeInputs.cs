using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class TradingEngineEvidenceRecorder
{
    public async Task RecordNativeCandlesAsync(Instrument instrument, IReadOnlyList<Candle> candles, CancellationToken token)
    {
        if (instrument.Type is not (InstrumentType.Index or InstrumentType.Future) || candles.Count == 0) return;
        var symbol = instrument.TradingSymbol;
        var market = symbol.StartsWith("BANKNIFTY", StringComparison.OrdinalIgnoreCase) ? "bank-nifty" :
            symbol.StartsWith("NIFTY", StringComparison.OrdinalIgnoreCase) ? "nifty" :
            symbol.StartsWith("SENSEX", StringComparison.OrdinalIgnoreCase) ? "sensex" : null;
        if (market is null) return;
        foreach (var source in candles.GroupBy(x => x.Source, StringComparer.Ordinal))
            await RecordReplayInputAsync(market, "market-data", "native/" + instrument.Id.ToString("N") + "/" + source.Key,
                source.Key, source.Select(c => new ReplayInputValue(
                    string.Create(CultureInfo.InvariantCulture, $"{c.OpenTimeUtc.UtcTicks}/{c.IntervalSeconds}"),
                    JsonSerializer.Serialize(new { instrument.Id, symbol, instrument.Type, instrument.ExpiryDate,
                        c.Source, c.OpenTimeUtc, c.IntervalSeconds, c.Open, c.High, c.Low, c.Close,
                        c.Volume, c.OpenInterest, c.IsValid }))).ToArray(), token, linkToCycle: false, appendOnly: true);
    }
}
