using System.Globalization;
using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;
using Binding = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.Binding;

namespace TradingSystem.Infrastructure.MarketData;

internal interface ISensexOptionSnapshots
{
    Task<Dictionary<string, Premium>> ClosesAsync(Binding[] contracts, DateTimeOffset end, CancellationToken token);
    Task<GrowwQuote?> TradeAsync(Binding binding, CancellationToken token);
}

internal sealed partial class UpstoxPaperDataClient : ISensexOptionSnapshots, ISensexVolumeCheck, ISensexUnrolledCheck, ISensexConflictClose
{
    private bool Verified(Binding b) => Enabled && b.Instrument.Exchange == "BSE" &&
        b.Instrument.TradingSymbol.StartsWith("SENSEX", StringComparison.Ordinal) &&
        CachedOptionKey(b.Instrument) == b.Key;

    internal async Task ReadLeaderClosesAsync(PeerTurnVolumeCache.Request request, CancellationToken token)
    {
        if (!Enabled || leaderCache == null || !request.FinalOnly || request.Missing.Count == 0 ||
            clock.GetUtcNow() < request.End || clock.GetUtcNow() >= request.Deadline) return;
        using var response = await GetAsync("https://api.upstox.com/v3/market-quote/ohlc?interval=I1&instrument_key=" +
            Uri.EscapeDataString(string.Join(',', request.Missing)), token);
        token.ThrowIfCancellationRequested();
        SupplyLeaders(leaderCache, request, response.RootElement, false, clock.GetUtcNow());
    }

    async Task<Dictionary<string, Premium>> ISensexOptionSnapshots.ClosesAsync(Binding[] contracts,
        DateTimeOffset end, CancellationToken token)
    {
        if (clock.GetUtcNow() < end || clock.GetUtcNow() >= end.AddMinutes(1)) return [];
        var keys = contracts.Where(Verified).Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
        if (keys.Count is 0 or > 22) return [];
        var repair = leaderCache?.RequestMissing(end, finalOnly: true);
        using var response = await GetAsync("https://api.upstox.com/v3/market-quote/ohlc?interval=I1&instrument_key=" +
            WithLeaders(keys, repair), token);
        var result = ParseOptionCloses(response.RootElement, keys, end);
        if (!token.IsCancellationRequested) SupplyLeaders(leaderCache, repair, response.RootElement, false, clock.GetUtcNow());
        foreach (var b in contracts)
            if (!Verified(b)) result.Remove(b.Key);
        return result;
    }

    internal static Dictionary<string, Premium> ParseOptionCloses(JsonElement root,
        IReadOnlySet<string> requested, DateTimeOffset end)
    {
        Dictionary<string, Premium> result = new(StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        var expected = end.AddMinutes(-1).ToUnixTimeMilliseconds();
        foreach (var field in Data(root).EnumerateObject())
        {
            var value = field.Value;
            if (Text(value, "instrument_token") is not { } key || !requested.Contains(key)) continue;
            if (!seen.Add(key)) { result.Remove(key); continue; }
            if (!value.TryGetProperty("prev_ohlc", out var bar) || bar.ValueKind != JsonValueKind.Object ||
                Number(bar, "ts") != expected) continue;
            var p = new Premium(Number(bar, "open"), Number(bar, "high"), Number(bar, "low"),
                Number(bar, "close"), Number(bar, "volume"), 0);
            if (p.Valid && p.Volume > 0 && decimal.IsInteger(p.Volume)) result.Add(key, p);
        }
        return result;
    }

    async Task<Dictionary<string, SensexContinuationFeed.TradeStamp>> ISensexVolumeCheck.ReadStampsAsync(
        Binding[] contracts, DateTimeOffset end, CancellationToken token)
    {
        if (clock.GetUtcNow() < end || clock.GetUtcNow() >= end.AddSeconds(1)) return [];
        var keys = contracts.Where(Verified).Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
        if (keys.Count is 0 or > 22) return [];
        var repair = leaderCache?.RequestMissing(end);
        using var response = await GetAsync("https://api.upstox.com/v3/market-quote/quotes?instrument_key=" +
            WithLeaders(keys, repair), token);
        var result = ParseStamps(response.RootElement, keys, end, clock.GetUtcNow());
        if (!token.IsCancellationRequested) SupplyLeaders(leaderCache, repair, response.RootElement, true, clock.GetUtcNow());
        foreach (var b in contracts)
            if (!Verified(b)) result.Remove(b.Key);
        return result;
    }

    internal static string WithLeaders(HashSet<string> keys, PeerTurnVolumeCache.Request? repair) =>
        Uri.EscapeDataString(string.Join(',', repair == null ? keys.AsEnumerable() : keys.Concat(repair.Missing)));

    // Do not couple equity recovery to option success, volume or subscription identity.
    internal static void SupplyLeaders(PeerTurnVolumeCache? cache, PeerTurnVolumeCache.Request? repair,
        JsonElement root, bool quotesOnly, DateTimeOffset received)
    {
        if (cache == null || repair == null || received < repair.End || received >= repair.Deadline ||
            quotesOnly && repair.FinalOnly) return;
        try
        {
            if (quotesOnly)
            {
                foreach (var (key,stamp) in ParseStamps(root, repair.Missing, repair.End, received))
                    cache.Supply(repair, key, stamp.Price, DateTimeOffset.FromUnixTimeMilliseconds(stamp.Epoch));
            }
            else
                foreach (var (key,bar) in ParseOptionCloses(root, repair.Missing, repair.End))
                    cache.Supply(repair, key, bar.Close);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or OverflowException)
        {
            // A bad equity row must not discard verified options. Keep the stream waiter.
        }
    }

    internal static Dictionary<string, SensexContinuationFeed.TradeStamp> ParseStamps(JsonElement root,
        IReadOnlySet<string> keys, DateTimeOffset end, DateTimeOffset received, DateTimeOffset? notBefore = null)
    {
        Dictionary<string, SensexContinuationFeed.TradeStamp> result = new(StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var field in Data(root).EnumerateObject())
        {
            var row = field.Value;
            if (Text(row, "instrument_token") is not { } key || !keys.Contains(key)) continue;
            if (!seen.Add(key)) { result.Remove(key); continue; }
            if (!DateTimeOffset.TryParse(Text(row, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var published) || published < end || published > received ||
                notBefore.HasValue && published < notBefore.Value ||
                !long.TryParse(Text(row, "last_trade_time"), CultureInfo.InvariantCulture, out var last) ||
                last < end.AddMinutes(-1).ToUnixTimeMilliseconds() || last >= end.ToUnixTimeMilliseconds()) continue;
            var price = Number(row, "last_price");
            var total = Number(row, "volume");
            if (price > 0 && total is > 0 and <= long.MaxValue && decimal.IsInteger(total))
                result[key] = new(last, price, (long)total);
        }
        return result;
    }

    // Until its next print Upstox can leave the completed I1 under live_ohlc.
    // Bracket that exact row with two post-boundary provider observations.
    async Task<Dictionary<string, Premium>> ISensexUnrolledCheck.ReadUnrolledAsync(Binding[] contracts,
        DateTimeOffset end, IReadOnlyDictionary<string, SensexContinuationFeed.TradeStamp> first,
        Action<IReadOnlyDictionary<string, Premium>> onFinals, CancellationToken token)
    {
        if (clock.GetUtcNow() < end || clock.GetUtcNow() >= end.AddSeconds(1)) return [];
        var keys = contracts.Where(Verified).Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
        if (keys.Count is 0 or > 22) return [];
        var query = Uri.EscapeDataString(string.Join(',', keys));
        using var bars = await GetAsync("https://api.upstox.com/v3/market-quote/ohlc?interval=I1&instrument_key=" + query, token);
        var after = clock.GetUtcNow();
        if (after < end || after >= end.AddSeconds(1) || token.IsCancellationRequested) return [];
        var finals = ParseOptionCloses(bars.RootElement, keys, end);
        foreach (var b in contracts)
            if (!Verified(b)) finals.Remove(b.Key);
        if (finals.Count != 0) onFinals(finals);
        keys.RemoveWhere(k => finals.ContainsKey(k) || !first.ContainsKey(k));
        if (keys.Count == 0) return [];
        query = Uri.EscapeDataString(string.Join(',', keys));
        using var quotes = await GetAsync("https://api.upstox.com/v3/market-quote/quotes?instrument_key=" + query, token);
        var second = ParseStamps(quotes.RootElement, keys, end, clock.GetUtcNow(), after);
        var verified = ParseUnrolled(bars.RootElement, first, second, end);
        foreach (var b in contracts)
            if (!Verified(b)) verified.Remove(b.Key);
        return verified;
    }

    internal static Dictionary<string, Premium> ParseUnrolled(JsonElement root,
        IReadOnlyDictionary<string, SensexContinuationFeed.TradeStamp> first,
        IReadOnlyDictionary<string, SensexContinuationFeed.TradeStamp> second, DateTimeOffset end)
    {
        Dictionary<string, Premium> result = new(StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        var start = end.AddMinutes(-1).ToUnixTimeMilliseconds();
        foreach (var field in Data(root).EnumerateObject())
        {
            var row = field.Value;
            if (Text(row, "instrument_token") is not { } key ||
                !first.TryGetValue(key, out var stamp) || !second.TryGetValue(key, out var match) ||
                stamp != match || stamp.Epoch < start || stamp.Epoch >= end.ToUnixTimeMilliseconds()) continue;
            if (!seen.Add(key)) { result.Remove(key); continue; }
            if (!row.TryGetProperty("live_ohlc", out var bar) || bar.ValueKind != JsonValueKind.Object ||
                Number(bar, "ts") != start || !row.TryGetProperty("prev_ohlc", out var prior) ||
                prior.ValueKind != JsonValueKind.Object || Number(prior, "ts") <= 0 ||
                Number(prior, "ts") >= start) continue;
            var p = new Premium(Number(bar,"open"), Number(bar,"high"), Number(bar,"low"),
                Number(bar,"close"), Number(bar,"volume"), 0);
            if (p.Valid && p.Volume > 0 && decimal.IsInteger(p.Volume) && p.Volume <= stamp.Total &&
                p.Close == stamp.Price && Number(row, "last_price") == stamp.Price)
                result[key] = p;
        }
        return result;
    }

    async Task<GrowwQuote?> ISensexOptionSnapshots.TradeAsync(Binding binding, CancellationToken token)
    {
        if (!Verified(binding)) return null;
        using var response = await GetAsync("https://api.upstox.com/v3/market-quote/quotes?instrument_key=" +
            Uri.EscapeDataString(binding.Key), token);
        if (!Verified(binding)) return null;
        var received = clock.GetUtcNow();
        var rows = Data(response.RootElement).EnumerateObject().ToArray();
        return rows.Length == 1 && UpstoxReplayBackupCapture.TryRead(rows[0].Value, received,
            out var key, out var quote, out var published) && key == binding.Key
            ? quote with { Source = "Upstox", ObservedAtUtc = published } : null;
    }
}
