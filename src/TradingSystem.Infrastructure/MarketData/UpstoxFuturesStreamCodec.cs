using System.Text;

namespace TradingSystem.Infrastructure.MarketData;

internal static partial class UpstoxIndexStreamCodec
{
    // A small clock lead is not a missing packet. Keep the frame in socket
    // order, never advance a timestamp and never wait on a corrupt clock.
    internal static async ValueTask<DateTimeOffset> WaitForPublicationAsync(ReadOnlyMemory<byte> frame,
        DateTimeOffset arrival, TimeProvider clock, CancellationToken token)
    {
        var stamp = Number(frame.Span, 3);
        var lead = stamp - arrival.ToUnixTimeMilliseconds();
        if (lead is <= 0 or > 100) return arrival;
        // Timers can wake just before the wall clock rolls into the requested
        // millisecond. Retry only the remainder within the same 100ms budget.
        var began = clock.GetTimestamp();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var remaining = stamp - clock.GetUtcNow().ToUnixTimeMilliseconds();
            var budget = 100L - (long)clock.GetElapsedTime(began).TotalMilliseconds;
            if (remaining <= 0 || remaining > budget) break;
            await Task.Delay(TimeSpan.FromMilliseconds(remaining), clock, token);
        }
        token.ThrowIfCancellationRequested();
        return clock.GetUtcNow(); // ObserveMinutes still rejects any remaining clock lead.
    }

    // Decode the future, leadership panel and bounded Sensex option subscriptions.
    internal static void ObserveMinutes(ReadOnlySpan<byte> frame, DateTimeOffset received,
        IReadOnlyDictionary<string, string>? contracts, SensexMinuteCache? cache,
        IDictionary<string, DateTimeOffset>? seen = null, PeerTurnVolumeCache? leaders = null,
        SensexContinuationFeed? continuation = null, NiftyDecisionFeed? nifty = null,
        DateTimeOffset? socketArrival = null)
    {
        if ((contracts is not { Count: > 0 } && leaders == null && continuation == null && nifty == null) || frame.Length is 0 or > MaximumFrameBytes) return;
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
        if (type > 1) return;
        var arrived = socketArrival?.ToUnixTimeMilliseconds() ?? now;
        var invalidClock = published > now || published < now - 4000 || published > arrived + 100;
        if (invalidClock && nifty == null) return;
        reader = new Reader(frame);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 2 || wire != 2) { reader.Skip(wire); continue; }
            var entry = reader.Bytes();
            var key = Message(entry, 1);
            if (key.Length is 0 or > 128) continue;
            var identity = Encoding.UTF8.GetString(key);
            if (nifty != null && type == 1 &&
                (identity == NiftyDecisionFeed.SensexKey || nifty.Tracks(identity)))
                nifty.Receipts.Arrived(identity, arrived - published, !invalidClock && published > arrived);
            if (invalidClock) continue;
            if (nifty != null && type == 1 && identity == NiftyDecisionFeed.SensexKey)
            {
                try
                {
                    var full = Message(Message(Message(entry, 2), 2), 2);
                    if (!full.IsEmpty)
                    {
                        ReadNifty(full, true, identity, DateTimeOffset.FromUnixTimeMilliseconds(published), received, nifty);
                        continue;
                    }
                    var ltpc = Message(Message(entry, 2), 1);
                    var stamp = Number(ltpc, 2);
                    if (stamp <= published && Price(ltpc, 1) is { } price)
                        nifty.Print(identity, DateTimeOffset.FromUnixTimeMilliseconds(stamp == 0 ? published : stamp),
                            received, price, null);
                }
                catch (Exception error) when (error is InvalidDataException or OverflowException or ArgumentOutOfRangeException)
                {
                    // An invalid print cannot fill an incomplete window.
                }
                continue;
            }
            if (nifty != null && type == 1 && identity.StartsWith("NSE_", StringComparison.Ordinal) && nifty.Tracks(identity))
            {
                try
                {
                    var index = identity == NiftyDecisionFeed.CashKey;
                    var data = Message(Message(Message(entry, 2), 2), index ? 2 : 1);
                    if (data.IsEmpty) continue;
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(published);
                    ReadNifty(data, index, identity, at, received, nifty);
                    if (!index && seen != null) seen[identity] = received;
                }
                catch (Exception error) when (error is InvalidDataException or OverflowException or ArgumentOutOfRangeException)
                {
                    // Ignore malformed optional native bars; regular ingestion is independent.
                }
                continue;
            }
            if (continuation != null && identity.StartsWith("BSE_FO|", StringComparison.Ordinal) && continuation.Tracks(identity))
            {
                try
                {
                    var option = Message(Message(Message(entry, 2), 2), 1);
                    if (!option.IsEmpty)
                    {
                        ReadOption(option, identity, DateTimeOffset.FromUnixTimeMilliseconds(published),
                            received, continuation, type == 1);
                        if (seen != null) seen[identity] = received;
                    }
                }
                catch (Exception error) when (error is InvalidDataException or OverflowException or ArgumentOutOfRangeException)
                {
                    // Do not let a malformed option invalidate an unrelated index feed.
                }
                continue;
            }
            if (leaders != null && identity.StartsWith("NSE_EQ|", StringComparison.Ordinal))
            {
                try
                {
                    var stock = Message(Message(Message(entry, 2), 2), 1);
                    var ltpc = Message(stock, 1);
                    var stamp = Number(ltpc, 2);
                    if (type == 1 && stamp > 0 && stamp <= published && Price(ltpc, 1) is { } price)
                        leaders.Print(identity, DateTimeOffset.FromUnixTimeMilliseconds(stamp), price,
                            DateTimeOffset.FromUnixTimeMilliseconds(published));
                    if (ReadLeader(stock, identity, DateTimeOffset.FromUnixTimeMilliseconds(published), leaders)
                        && seen != null) seen[identity] = received;
                }
                catch (Exception error) when (error is InvalidDataException or OverflowException or ArgumentOutOfRangeException)
                {
                    // A corrupt optional equity row must not restart prices or futures.
                }
                continue;
            }
            if (cache == null || contracts == null || !contracts.TryGetValue(identity, out var symbol)) continue;
            try
            {
                var market = Message(Message(Message(entry, 2), 2), 1);
                if (market.IsEmpty) continue;
                ReadClosedFuture(market, symbol, DateTimeOffset.FromUnixTimeMilliseconds(published), cache);
                if (seen != null) seen[identity] = received;
            }
            catch (Exception error) when (error is InvalidDataException or OverflowException or ArgumentOutOfRangeException)
            {
                cache.Reset(symbol);
            }
        }
    }

    private static void ReadOption(ReadOnlySpan<byte> market, string key, DateTimeOffset published,
        DateTimeOffset received, SensexContinuationFeed feed, bool live)
    {
        var oi = Price(market, 7);
        var ltpc = Message(market, 1);
        var epoch = Number(ltpc, 2);
        var quantity = Number(market, 6);
        var price = Price(ltpc, 1);
        SensexContinuationFeed.TradeStamp? stamp = live && price is > 0 &&
            epoch > 0 && epoch <= published.ToUnixTimeMilliseconds() && quantity > 0
            ? new(epoch, price.Value, quantity) : null;
        var rows = new Reader(Message(market, 4));
        while (rows.Next(out var field, out var wire))
        {
            if (field != 1 || wire != 2) { rows.Skip(wire); continue; }
            var bar = rows.Bytes();
            if (!Message(bar, 1).SequenceEqual("I1"u8)) continue;
            if (Price(bar, 2) is { } open && Price(bar, 3) is { } high &&
                Price(bar, 4) is { } low && Price(bar, 5) is { } close)
                feed.Bar(key, DateTimeOffset.FromUnixTimeMilliseconds(Number(bar, 7)), published,
                    new(open, high, low, close, Number(bar, 6), oi ?? 0), stamp);
        }
        // Process any explicit native final before checking a quiet close.
        if (stamp is { } observed) feed.ConfirmPublishedStamp(key, published, observed);
        if (!live || price is not { } last) return;
        if (epoch <= 0 || epoch > published.ToUnixTimeMilliseconds()) return;
        var book = Message(Message(market, 2), 1);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(epoch);
        feed.Print(key, at, received, new(last, epoch, Price(book, 2), Number(book, 1),
            Price(book, 4), Number(book, 3), quantity, oi, null)
            { Source = "Upstox", ObservedAtUtc = received });
    }

    private static void ReadNifty(ReadOnlySpan<byte> data, bool index, string key, DateTimeOffset published,
        DateTimeOffset received, NiftyDecisionFeed feed)
    {
        var ltpc = Message(data, 1);
        var stamp = Number(ltpc, 2);
        if (!index && stamp > 0 && stamp <= published.ToUnixTimeMilliseconds() && Price(ltpc, 1) is { } future)
            feed.Print(key, DateTimeOffset.FromUnixTimeMilliseconds(stamp), received, future, Number(data, 6), published);
        var rows = new Reader(Message(data, index ? 2 : 4));
        while (rows.Next(out var field, out var wire))
        {
            if (field != 1 || wire != 2) { rows.Skip(wire); continue; }
            var bar = rows.Bytes();
            if (!Message(bar, 1).SequenceEqual("I1"u8)) continue;
            if (Price(bar, 2) is { } open && Price(bar, 3) is { } high &&
                Price(bar, 4) is { } low && Price(bar, 5) is { } close)
                feed.ObserveBar(key, DateTimeOffset.FromUnixTimeMilliseconds(Number(bar, 7)),
                    published, open, high, low, close, Number(bar, 6));
        }
        // Indices need not have a last-trade timestamp. Use the exchange feed's
        // publication clock on a live index frame, never the local receipt time.
        if (index && Price(ltpc, 1) is { } price && stamp <= published.ToUnixTimeMilliseconds())
        {
            var at = stamp == 0 ? published : DateTimeOffset.FromUnixTimeMilliseconds(stamp);
            feed.Print(key, at, received, price, null);
            if (key == NiftyDecisionFeed.CashKey) feed.ObserveSpot(at, received, price);
        }
    }

    private static void ReadClosedFuture(ReadOnlySpan<byte> market, string symbol, DateTimeOffset published,
        SensexMinuteCache cache)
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
