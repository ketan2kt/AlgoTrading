using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using Proof = TradingSystem.Infrastructure.MarketData.NiftyDecisionFeed.FutureProof;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class UpstoxPaperDataClient
{
    // Independent of the intraday history cache. Never use live_ohlc for
    // Sensex, even if the quote appears to have stopped changing.
    internal async Task<GrowwHistoricalCandle?> ReadSensexFutureCloseAsync(Instrument contract,
        DateTimeOffset end, CancellationToken token)
    {
        if (!Enabled || contract.Exchange != "BSE" || !contract.IsActive || !EntryFuture(contract) ||
            contract.ExpiryDate is not { } expiry || expiry < Today ||
            contract.TradingSymbol != "SENSEX" + expiry.ToString("yyMMM", CultureInfo.InvariantCulture).ToUpperInvariant() + "FUT" ||
            CachedDerivativeKey(contract) is not { } key || clock.GetUtcNow() < end ||
            clock.GetUtcNow() >= end.AddSeconds(1)) return null;
        using var bars = await GetAsync("https://api.upstox.com/v3/market-quote/ohlc?interval=I1&instrument_key=" +
            Uri.EscapeDataString(key), token);
        return !token.IsCancellationRequested && clock.GetUtcNow() < end.AddSeconds(1) &&
            CachedDerivativeKey(contract) == key ? SensexPrevious(bars.RootElement, key, end) : null;
    }

    internal static GrowwHistoricalCandle? SensexPrevious(JsonElement root, string key, DateTimeOffset end)
    {
        if (!key.StartsWith("BSE_FO|", StringComparison.Ordinal) || end.Ticks % TimeSpan.TicksPerMinute != 0 ||
            !ParseOptionCloses(root, new HashSet<string>(StringComparer.Ordinal) { key }, end)
                .TryGetValue(key, out var bar) || bar.Volume > long.MaxValue) return null;
        return new(end.AddMinutes(-1).ToOffset(TimeSpan.FromMinutes(330))
            .ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            bar.Open, bar.High, bar.Low, bar.Close, (long)bar.Volume, null);
    }

    // One bounded quote / OHLC / quote sequence only for an incomplete
    // minute. A rolled prev_ohlc is already final. An unrolled live_ohlc
    // needs identical post-boundary exchange evidence on both sides.
    internal async Task<Proof?> ReadFutureProofAsync(Instrument contract, string key,
        DateTimeOffset end, CancellationToken token)
    {
        bool Current() => clock.GetUtcNow() >= end && clock.GetUtcNow() < end.AddSeconds(1) &&
            Enabled && contract.IsActive && contract.Type == InstrumentType.Future &&
            contract.Exchange == "NSE" && CachedDerivativeKey(contract) == key;
        if (!Current()) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal) { key };
        var query = Uri.EscapeDataString(key);
        const string api = "https://api.upstox.com/v3/market-quote/";
        var url = api + "quotes?instrument_key=" + query;
        using var first = await GetAsync(url, token);
        var before = ParseStamps(first.RootElement, keys, end, clock.GetUtcNow());
        if (!Current()) return null;
        using var bars = await GetAsync(api + "ohlc?interval=I1&instrument_key=" + query, token);
        var received = clock.GetUtcNow();
        if (!Current()) return null;
        if (ParseOptionCloses(bars.RootElement, keys, end).TryGetValue(key, out var closed))
            return new(closed, null);
        if (!before.TryGetValue(key, out var stamp)) return null;
        using var second = await GetAsync(url, token);
        var after = ParseStamps(second.RootElement, keys, end, clock.GetUtcNow(), received);
        return Current() && ParseUnrolled(bars.RootElement, before, after, end).TryGetValue(key, out var row)
            ? new(row, stamp) : null;
    }
}
