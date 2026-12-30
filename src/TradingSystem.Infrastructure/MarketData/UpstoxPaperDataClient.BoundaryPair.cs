using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class UpstoxPaperDataClient
{
    // A cold socket cannot reconstruct the beginning of an in-flight minute.
    // Accept only the provider's previous I1, never live_ohlc or a last price.
    internal sealed record BoundaryPair(GrowwHistoricalCandle? Cash, GrowwHistoricalCandle? Future);

    internal async Task<BoundaryPair?> ReadBoundaryPairAsync(Instrument index, Instrument? future,
        DateTimeOffset end, CancellationToken token)
    {
        var began = clock.GetUtcNow();
        if (!Enabled || began < end || began >= end.AddMilliseconds(760) ||
            index is not { IsActive: true, Type: InstrumentType.Index } ||
            (index.Exchange, index.TradingSymbol) is not (("NSE", "NIFTY") or ("BSE", "SENSEX")))
            return null;
        var key = await KeyAsync(index, token);
        // Sensex futures have their own proof. Share one Nifty read for both legs.
        var contract = index.Exchange == "NSE" && future is { IsActive: true, Exchange: "NSE",
            Type: InstrumentType.Future, ExpiryDate: { } expiry } && expiry >= Today &&
            future.TradingSymbol.StartsWith("NIFTY", StringComparison.Ordinal)
            ? CachedDerivativeKey(future) : null;
        using var result = await GetAsync("https://api.upstox.com/v3/market-quote/ohlc?interval=I1&instrument_key=" +
            Uri.EscapeDataString(contract == null ? key : key + "," + contract), token);
        if (token.IsCancellationRequested || clock.GetUtcNow() >= end.AddMilliseconds(950) ||
            contract != null && CachedDerivativeKey(future!) != contract) return null;
        return ParseBoundaryPair(result.RootElement, key, contract, end);
    }

    internal static BoundaryPair? ParseBoundaryPair(JsonElement root, string index, string? future, DateTimeOffset end)
    {
        if (end.Ticks % TimeSpan.TicksPerMinute != 0 ||
            index != NiftyDecisionFeed.CashKey && index != NiftyDecisionFeed.SensexKey ||
            future != null && (index != NiftyDecisionFeed.CashKey || !future.StartsWith("NSE_FO|",StringComparison.Ordinal)) ||
            Data(root) is not { ValueKind: JsonValueKind.Object } data) return null;
        var expected = end.AddMinutes(-1);
        var stamp = expected.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        GrowwHistoricalCandle? cash = null, contract = null;
        var seen = false;
        foreach (var entry in data.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object || Text(entry.Value, "instrument_token") != index) continue;
            if (seen) return null;
            seen = true;
            if (!entry.Value.TryGetProperty("prev_ohlc", out var bar) || bar.ValueKind != JsonValueKind.Object ||
                Number(bar,"ts") != expected.ToUnixTimeMilliseconds()) continue;
            var o = Number(bar,"open");
            var h = Number(bar,"high");
            var l = Number(bar,"low");
            var c = Number(bar,"close");
            if (l <= 0 || l > Math.Min(o,c) || h < Math.Max(o,c)) continue;
            // An index is price-only. Its volume never confirms a futures trade.
            cash = new(stamp,o,h,l,c,0,null);
        }
        if (future != null && ParseOptionCloses(root, new HashSet<string>(StringComparer.Ordinal) { future }, end)
            .TryGetValue(future, out var p) && p.Volume <= long.MaxValue)
            contract = new(stamp,p.Open,p.High,p.Low,p.Close,(long)p.Volume,null);
        return new(cash,contract);
    }
}
