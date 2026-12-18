using System.Text;

namespace TradingSystem.Infrastructure.MarketData;

internal static partial class UpstoxIndexStreamCodec
{
    // V3 Feed.fullFeed(2).marketFF(1), LTPC(1), marketLevel(2), vtt(6).
    internal static void ObserveFutures(ReadOnlySpan<byte> frame, DateTimeOffset received,
        IReadOnlyDictionary<string, FuturesDisplayContract> contracts, WorkspaceFuturesPressureCache? cache,
        IDictionary<string, DateTimeOffset>? seen = null, PeerTurnVolumeCache? leaders = null)
    {
        if ((contracts.Count == 0 && leaders == null) || frame.Length is 0 or > MaximumFrameBytes) return;
        var reader = new Reader(frame);
        long published = 0;
        ulong type = 0;
        while (reader.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 0) type = reader.Varint();
            else if (field == 3 && wire == 0) published = checked((long)reader.Varint());
            else reader.Skip(wire);
        }
        var now = received.ToUnixTimeMilliseconds();
        if (type > 1 || published > now || published < now - 4000) return;
        reader = new Reader(frame);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 2 || wire != 2) { reader.Skip(wire); continue; }
            var entry = reader.Bytes();
            var key = Message(entry, 1);
            if (key.Length is 0 or > 128) continue;
            var identity = Encoding.UTF8.GetString(key);
            if (leaders != null && identity.StartsWith("NSE_EQ|", StringComparison.Ordinal))
            {
                try
                {
                    var stock = Message(Message(Message(entry, 2), 2), 1);
                    if (ReadLeader(stock, identity, DateTimeOffset.FromUnixTimeMilliseconds(published), leaders)
                        && seen != null) seen[identity] = received;
                }
                catch (Exception error) when (error is InvalidDataException or OverflowException or ArgumentOutOfRangeException)
                {
                    // A corrupt optional equity row must not restart prices or futures.
                }
                continue;
            }
            if (cache == null || !contracts.TryGetValue(identity, out var contract)) continue;
            try
            {
                var market = Message(Message(Message(entry, 2), 2), 1);
                if (market.IsEmpty) continue;
                var ltpc = Message(market, 1);
                var levels = Message(market, 2);
                var book = Message(levels, 1);
                var last = Number(ltpc, 2);
                var stamp = last > 0 && last <= published
                    ? DateTimeOffset.FromUnixTimeMilliseconds(last) : (DateTimeOffset?)null;
                var bidSize = Number(book, 1);
                var askSize = Number(book, 3);
                var bid = bidSize > 0 ? Price(book, 2) : null;
                var ask = askSize > 0 ? Price(book, 4) : null;
                var price = Price(ltpc, 1);
                var volume = Number(market, 6);
                var quantity = Number(ltpc, 3);
                // A heartbeat, a repeated last trade or missing depth must not
                // suppress recovery of just this contract. Never count a book
                // update as an additional trade.
                if (contract.Option is { } leg && leg.Key != identity) continue;
                var advanced = cache.Observe(contract.Market, contract.Symbol, "Upstox", received,
                    stamp, price, volume, quantity, DateTimeOffset.FromUnixTimeMilliseconds(published), bid, ask,
                    option: contract.Option, bidSize: bidSize, askSize: askSize, second: SecondLevel(levels));
                if (advanced && seen != null && stamp is { } trade && price > 0 && quantity > 0 &&
                    volume >= quantity && bid > 0 && ask > bid &&
                    (!seen.TryGetValue(identity, out var prior) || trade > prior))
                    seen[identity] = trade;
                if (contract is { Market: "sensex", Option: null })
                    ReadClosedFuture(market,contract.Symbol,DateTimeOffset.FromUnixTimeMilliseconds(published),cache);
            }
            catch (Exception e) when (e is InvalidDataException or OverflowException)
            {
                if (contract.Option is { } leg) cache.RenewLeg(leg, received);
                else cache.Reset("Upstox", contract.Market);
            }
        }
    }

    private static void ReadClosedFuture(ReadOnlySpan<byte> market, string symbol, DateTimeOffset published,
        WorkspaceFuturesPressureCache cache)
    {
        var rows = new Reader(Message(market,4));
        while (rows.Next(out var field, out var wire))
        {
            if (field != 1 || wire != 2) { rows.Skip(wire); continue; }
            var bar = rows.Bytes();
            if (!Message(bar,1).SequenceEqual("I1"u8)) continue;
            var epoch = Number(bar,7);
            if (epoch <= 0 || epoch > published.ToUnixTimeMilliseconds() - 60000 ||
                epoch % 60000 != 0) continue;
            if (Price(bar,2) is { } open && Price(bar,3) is { } high &&
                Price(bar,4) is { } low && Price(bar,5) is { } close)
                cache.ObserveClosedFuture(symbol,DateTimeOffset.FromUnixTimeMilliseconds(epoch),
                    published,open,high,low,close,Number(bar,6));
        }
    }

    private static PressureDepthLevel? SecondLevel(ReadOnlySpan<byte> levels)
    {
        try
        {
            var rows = new Reader(levels);
            var first = true;
            while (rows.Next(out var field, out var wire))
            {
                if (field != 1 || wire != 2) { rows.Skip(wire); continue; }
                var level = rows.Bytes();
                if (first) { first = false; continue; }
                if (Price(level, 2) is not { } bid || Price(level, 4) is not { } ask) return null;
                return new PressureDepthLevel(bid, Number(level, 1), ask, Number(level, 3));
            }
        }
        catch (Exception error) when (error is InvalidDataException or OverflowException)
        {
            // A malformed optional level must not erase a valid first level.
        }
        return null;
    }

    // MarketFullFeed.marketOHLC(4).ohlc(1) repeats daily and minute bars.
    private static bool ReadLeader(ReadOnlySpan<byte> stock, string key, DateTimeOffset published, PeerTurnVolumeCache cache)
    {
        var rows = new Reader(Message(stock, 4));
        var updated = false;
        while (rows.Next(out var field, out var wire))
        {
            if (field != 1 || wire != 2) { rows.Skip(wire); continue; }
            var bar = rows.Bytes();
            if (!Message(bar, 1).SequenceEqual("I1"u8)) continue;
            var open = DateTimeOffset.FromUnixTimeMilliseconds(Number(bar, 7));
            updated |= cache.Observe(key, open, Number(bar, 6), published, Price(bar, 5));
        }
        return updated;
    }

    private static ReadOnlySpan<byte> Message(ReadOnlySpan<byte> data, int target)
    {
        var r = new Reader(data);
        while (r.Next(out var field, out var wire))
            if (field == target && wire == 2) return r.Bytes(); else r.Skip(wire);
        return default;
    }

    private static long Number(ReadOnlySpan<byte> data, int target)
    {
        var r = new Reader(data);
        while (r.Next(out var field, out var wire))
            if (field == target && wire == 0) return checked((long)r.Varint()); else r.Skip(wire);
        return 0;
    }

    private static decimal? Price(ReadOnlySpan<byte> data, int target)
    {
        var r = new Reader(data);
        while (r.Next(out var field, out var wire))
            if (field == target && wire == 1)
            {
                var value = r.Double();
                return value is > 0 and < 1_000_000_000 ? (decimal)value : null;
            }
            else r.Skip(wire);
        return null;
    }
}
