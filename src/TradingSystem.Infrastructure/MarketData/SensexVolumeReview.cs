using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// Evidence only. Inspect the previous miss in the next routine full-history
// response, before zero placeholders are stripped from executable data.
internal sealed class SensexVolumeReview
{
    internal sealed record Receipt(Guid ContractId, string Symbol, DateTimeOffset Close,
        long? Groww = null, long? Upstox = null)
    {
        public string Status => (Groww, Upstox) switch
        {
            (null, null) => "Unresolved",
            (not null, not null) when Groww != Upstox => "Disagreement",
            (> 0, _) or (_, > 0) => "Positive",
            _ => "Zero"
        };
    }

    private readonly Lock gate = new();
    private Receipt? pending;
    internal sealed record Sample(Guid Contract, string Symbol, DateTimeOffset Through, GrowwHistoricalCandles Rows);
    private readonly Dictionary<string, Sample> samples = [];

    // A one-bar repair must not overwrite a full-session response. Diagnostics
    // only: no broker I/O here and no sampled value is fed back into decisions.
    internal Sample[] Samples()
    {
        lock (gate) return samples.Values.ToArray();
    }

    internal Receipt? Roll(DateTimeOffset close, Receipt? next)
    {
        lock (gate)
        {
            var result = pending?.Close == close.AddMinutes(-1) ? pending : null;
            pending = next;
            return result;
        }
    }

    internal void Observe(Guid contract, string provider, DateTimeOffset close, GrowwHistoricalCandles rows,
        string? symbol = null)
    {
        if (rows.IntervalInMinutes != 1 || rows.Source != provider || provider is not ("Groww" or "Upstox")) return;
        lock (gate)
        {
            if (!string.IsNullOrWhiteSpace(symbol) && rows.Candles.Count is > 1 and <= 375 &&
                (!samples.TryGetValue(provider, out var prior) || close >= prior.Through))
                samples[provider] = new(contract, symbol, close, rows with { Candles = rows.Candles.ToArray() });
            if (pending is not { } target || target.ContractId != contract ||
                target.Close != close.AddMinutes(-1)) return;
            var expected = target.Close.AddMinutes(-1).ToOffset(TimeSpan.FromMinutes(330))
                .ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            long? volume = null;
            foreach (var bar in rows.Candles)
            {
                if (bar.SourceTimestamp != expected) continue;
                if (bar.VolumeOmitted || bar.Volume < 0 || volume.HasValue && bar.Volume != volume) return;
                volume = bar.Volume;
            }
            if (volume == null) return;
            pending = provider == "Groww"
                ? target with { Groww = volume }
                : target with { Upstox = volume };
        }
    }
}
