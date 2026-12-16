using System.Text.Json;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed record SensexPressureLeg(string Key, DateOnly Expiry, int Strike, bool IsPut, int Lot)
{
    internal string Label => FormattableString.Invariant($"SENSEX {Expiry:yyyy-MM-dd} {Strike}{(IsPut ? "PE" : "CE")}");
}

// Build once from today's existing master. Incomplete pairs never borrow a
// leg from another expiry. No broker lookup on the socket or decision path.
internal sealed class SensexPressureChain
{
    private readonly Dictionary<(int Strike, bool Put), SensexPressureLeg?> legs = new();
    private readonly DateOnly expiry;

    private SensexPressureChain(DateOnly date) => expiry = date;

    internal static int Atm(decimal price) => (int)decimal.Round(price / 100m, MidpointRounding.AwayFromZero) * 100;

    internal static SensexPressureChain? FromCatalog(DateOnly today, IEnumerable<JsonElement> rows)
    {
        SensexPressureChain? nearest = null;
        foreach (var row in rows)
        {
            string? Field(string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            decimal Number(string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
                v.TryGetDecimal(out var n) ? n : 0;
            if (row.ValueKind != JsonValueKind.Object || Field("segment") != "BSE_FO" ||
                Field("underlying_symbol") != "SENSEX" || Field("instrument_type") is not ("CE" or "PE") ||
                Field("underlying_key") != UpstoxReplayBackupCapture.IndexKey("SENSEX")) continue;
            var epoch = Number("expiry");
            if (epoch is < 1_000_000_000_000 or > 4_000_000_000_000 || epoch % 1 != 0) continue;
            var date = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds((long)epoch)
                .ToOffset(WorkspaceFuturesPressureCache.India).Date);
            if (date < today || nearest != null && date > nearest.expiry) continue;
            if (nearest == null || date < nearest.expiry) nearest = new(date);
            var strike = Number("strike_price");
            var lot = Number("lot_size");
            if (strike is <= 0 or > 1_000_000 || strike % 100 != 0 || lot is <= 0 or > 100_000 || lot % 1 != 0 ||
                Field("exchange_token") is not { Length: > 0 } token || !token.All(char.IsAsciiDigit) ||
                Field("instrument_key") is not { } key || key != "BSE_FO|" + token) continue;
            var id = ((int)strike, Field("instrument_type") == "PE");
            if (!nearest.legs.TryAdd(id, new(key, date, id.Item1, id.Item2, (int)lot))) nearest.legs[id] = null;
        }
        return nearest;
    }

    // Keep one spare pair warm either side, so a one-strike ATM move does
    // not normally reset five minutes of evidence. Only three pairs vote.
    internal IEnumerable<SensexPressureLeg> Around(int center)
    {
        for (var k = center - 200; k <= center + 200; k += 100)
        {
            if (legs.GetValueOrDefault((k, false)) is not { } call ||
                legs.GetValueOrDefault((k, true)) is not { } put || call.Lot != put.Lot) continue;
            yield return call;
            yield return put;
        }
    }
}
