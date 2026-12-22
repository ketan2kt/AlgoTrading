using System.Buffers.Binary;
using System.Text;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

// LTPC and native index/futures/option subsets of the official V3 schema:
// https://assets.upstox.com/feed/market-data-feed/v3/MarketDataFeed.proto
// FeedResponse(type1, feeds2, currentTs3), map(key1,value2), Feed(ltpc1), LTPC(ltp1,ltt2).
internal static partial class UpstoxIndexStreamCodec
{
    internal const int MaximumFrameBytes = 65536;
    internal static readonly IReadOnlyDictionary<string, string> Markets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [UpstoxReplayBackupCapture.IndexKey("NIFTY")!] = "nifty",
        [UpstoxReplayBackupCapture.IndexKey("SENSEX")!] = "sensex",
    };
    internal static IReadOnlyList<WorkspaceIndexQuote> Decode(ReadOnlySpan<byte> bytes, DateTimeOffset received)
        => Decode(bytes, received, Markets, allowPublicationClock: true);

    internal static IReadOnlyList<WorkspaceIndexQuote> Decode(ReadOnlySpan<byte> bytes, DateTimeOffset received,
        IReadOnlyDictionary<string, string> permitted, bool allowPublicationClock)
    {
        if (bytes.Length is 0 or > MaximumFrameBytes) throw new InvalidDataException("Invalid index frame size.");
        var reader = new Reader(bytes); var type = 0; long published = 0;
        var entries = new List<(string Key, double Price, long At)>();
        while (reader.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 0) type = checked((int)reader.Varint());
            else if (field == 3 && wire == 0) published = checked((long)reader.Varint());
            else if (field == 2 && wire == 2)
            {
            if (entries.Count >= 256) throw new InvalidDataException("Unexpected index frame capacity.");
                entries.Add(Entry(reader.Bytes(), allowPublicationClock ? null : permitted));
            }
            else reader.Skip(wire);
        }
        if (type is not (0 or 1)) return []; // Status/heartbeat is not a quote.
        if (published > received.ToUnixTimeMilliseconds() || published > 0 &&
            received.ToUnixTimeMilliseconds() - published > 4000) return [];
        var rows = new List<WorkspaceIndexQuote>(3); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!permitted.TryGetValue(entry.Key, out var market)) continue;
            if (!seen.Add(market)) throw new InvalidDataException("Duplicate index frame identity.");
            // Indices are not traded. Use the ORIGINAL broker publication clock
            // only when no last-event clock was supplied; never use local receipt.
            var stamp = entry.At > 0 ? entry.At : allowPublicationClock ? published : 0;
            if (entry.Price is not (> 0 and < 1_000_000_000) || !double.IsFinite(entry.Price) ||
                stamp < 1_577_836_800_000 || stamp > received.ToUnixTimeMilliseconds() ||
                received.ToUnixTimeMilliseconds() - stamp > 4000 || published > 0 && stamp > published) continue;
            rows.Add(new(market, (decimal)entry.Price, "Upstox stream", DateTimeOffset.FromUnixTimeMilliseconds(stamp), received));
        }
        return rows;
    }

    private static (string Key, double Price, long At) Entry(ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, string>? held)
    {
        var reader = new Reader(bytes); string key = ""; ReadOnlySpan<byte> feed = default;
        while (reader.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 2) { var name = reader.Bytes(); if (name.Length > 128) throw new InvalidDataException("Invalid index identity."); key = Encoding.UTF8.GetString(name); }
            else if (field == 2 && wire == 2) feed = reader.Bytes();
            else reader.Skip(wire);
        }
        var value = new Reader(feed); ReadOnlySpan<byte> ltpc = default;
        while (value.Next(out var field, out var wire))
            if (field == 1 && wire == 2) ltpc = value.Bytes(); else value.Skip(wire);
        // Full mode also embeds LTPC; never use the book timestamp for a trade.
        if (ltpc.IsEmpty && (held?.ContainsKey(key) == true || held == null && Markets.ContainsKey(key)))
        {
            try
            {
                var nested = Message(Message(Message(feed, 2), held == null ? 2 : 1), 1);
                return (key, (double)(Price(nested, 1) ?? 0), Number(nested, 2));
            }
            catch (Exception ex) when (ex is InvalidDataException or OverflowException) { return (key, 0, 0); }
        }
        var quote = new Reader(ltpc); double price = 0; long at = 0;
        while (quote.Next(out var field, out var wire))
            if (field == 1 && wire == 1) price = quote.Double();
            else if (field == 2 && wire == 0) at = checked((long)quote.Varint());
            else quote.Skip(wire);
        return (key, price, at);
    }
    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        internal bool Next(out int field, out int wire)
        {
            if (remaining.IsEmpty) { field = wire = 0; return false; }
            var tag = Varint(); field = checked((int)(tag >> 3)); wire = (int)(tag & 7);
            if (field == 0) throw new InvalidDataException("Invalid index field.");
            return true;
        }
        internal ulong Varint()
        {
            ulong value = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (remaining.IsEmpty) throw new InvalidDataException("Truncated index field.");
                var current = remaining[0]; remaining = remaining[1..];
                if (shift == 63 && current > 1) throw new InvalidDataException("Index field overflow.");
                value |= (ulong)(current & 127) << shift;
                if ((current & 128) == 0) return value;
            }
            throw new InvalidDataException("Index field overflow.");
        }
        internal ReadOnlySpan<byte> Bytes()
        {
            var length = checked((int)Varint());
            if (length > remaining.Length) throw new InvalidDataException("Truncated index message.");
            var result = remaining[..length]; remaining = remaining[length..]; return result;
        }
        internal double Double()
        {
            if (remaining.Length < 8) throw new InvalidDataException("Truncated index number.");
            var result = BinaryPrimitives.ReadDoubleLittleEndian(remaining); remaining = remaining[8..]; return result;
        }
        internal void Skip(int wire)
        {
            if (wire == 0) { Varint(); return; }
            if (wire == 2) { Bytes(); return; }
            var count = wire switch { 1 => 8, 5 => 4, _ => throw new InvalidDataException("Invalid index wire type.") };
            if (remaining.Length < count) throw new InvalidDataException("Truncated index field.");
            remaining = remaining[count..];
        }
    }
}
