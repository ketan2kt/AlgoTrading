using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using System.Collections.Concurrent;

namespace TradingSystem.Infrastructure.Diagnostics;

internal sealed partial class TradingEngineEvidenceRecorder
{
    private readonly ConcurrentDictionary<(DateOnly Date, Guid Instrument, string Source, int Interval), byte> nativeCheckpoints = new();

    public bool RequiresNativeCheckpoint(Instrument instrument, string source, int intervalSeconds)
    {
        var local = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
        return instrument.Type is InstrumentType.Index or InstrumentType.Future &&
            local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            TimeOnly.FromDateTime(local.DateTime) >= new TimeOnly(9, 0) &&
            TimeOnly.FromDateTime(local.DateTime) <= new TimeOnly(15, 35) &&
            !nativeCheckpoints.ContainsKey((DateOnly.FromDateTime(local.DateTime), instrument.Id, source, intervalSeconds));
    }

    public Task RecordNativeCheckpointAsync(Instrument instrument, IReadOnlyList<Candle> candles, CancellationToken token) =>
        RecordNativeCoreAsync(instrument, candles, fullCheckpoint: true, token);

    public async Task RecordNativeCandlesAsync(Instrument instrument, IReadOnlyList<Candle> candles, CancellationToken token)
        => await RecordNativeCoreAsync(instrument, candles, fullCheckpoint: false, token);

    private async Task RecordNativeCoreAsync(Instrument instrument, IReadOnlyList<Candle> candles, bool fullCheckpoint, CancellationToken token)
    {
        if (instrument.Type is not (InstrumentType.Index or InstrumentType.Future) || candles.Count == 0) return;
        var symbol = instrument.TradingSymbol;
        var market = symbol.StartsWith("BANKNIFTY", StringComparison.OrdinalIgnoreCase) ? "bank-nifty" :
            symbol.StartsWith("NIFTY", StringComparison.OrdinalIgnoreCase) ? "nifty" :
            symbol.StartsWith("SENSEX", StringComparison.OrdinalIgnoreCase) ? "sensex" : null;
        if (market is null) return;
        foreach (var source in candles.GroupBy(x => x.Source, StringComparer.Ordinal))
        {
            var saved = await RecordReplayInputAsync(market, "market-data", "native/" + instrument.Id.ToString("N") + "/" + source.Key,
                source.Key, source.Select(c => new ReplayInputValue(
                    string.Create(CultureInfo.InvariantCulture, $"{c.OpenTimeUtc.UtcTicks}/{c.IntervalSeconds}"),
                    JsonSerializer.Serialize(new { instrument.Id, symbol, instrument.Type, instrument.ExpiryDate,
                        c.Source, c.OpenTimeUtc, c.IntervalSeconds, c.Open, c.High, c.Low, c.Close,
                        c.Volume, c.OpenInterest, c.IsValid }))).ToArray(), token, linkToCycle: false, appendOnly: true);
            if (saved && fullCheckpoint)
            {
                var day = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5)).DateTime);
                foreach (var stale in nativeCheckpoints.Keys.Where(x => x.Date != day)) nativeCheckpoints.TryRemove(stale, out _);
                foreach (var interval in source.Select(x => x.IntervalSeconds).Distinct())
                    nativeCheckpoints[(day, instrument.Id, source.Key, interval)] = 1;
            }
        }
    }
}
