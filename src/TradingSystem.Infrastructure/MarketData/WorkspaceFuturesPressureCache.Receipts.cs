using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class WorkspaceFuturesPressureCache
{
    // An independent counter for the existing REST quote worker. Never sum with
    // the websocket, reuse the response's post-trade book or touch spot quotes.
    internal void ObserveReceipt(string market, string symbol, int lot, GrowwQuote quote, DateTimeOffset received)
    {
        if (market is not ("nifty" or "sensex") || quote.Source != "Groww" || lot is <= 1 or > 100000 ||
            quote.Volume is not > 0 or >= 1_000_000_000_000_000 || decimal.Truncate(quote.Volume.Value) != quote.Volume ||
            quote.LastTradeQuantity is not > 0 || quote.LastPrice is <= 0 or >= 1_000_000_000 ||
            quote.LastTradeTimeEpochMilliseconds is not > 0 or > 253402300799999L ||
            GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds) is not { } at || !InSession(at) ||
            at > received || received > clock.GetUtcNow() || received - at > TimeSpan.FromSeconds(4) ||
            NiftyClosedMinuteRefresh.CloseAt(received) != NiftyClosedMinuteRefresh.CloseAt(at)) return;
        lock (gate)
        {
            if (!series.TryGetValue((market, "Groww"), out var stream) ||
                stream.Contract != symbol || stream.Date != received.ToOffset(India).Date) return;
            var native = stream.Receipts ??= new Series(symbol,stream.Date,"Groww",receipts:true);
            native.Trade(at,received,quote.LastPrice,quote.Volume.Value,quote.LastTradeQuantity,lot);
            if (series.TryGetValue((market,"Upstox"),out var peer) &&
                peer.Contract == symbol && peer.Date == stream.Date) native.CheckVolumeUnits(peer);
        }
    }

    internal PressureMinuteHealth? ReceiptHealth(string market, DateTimeOffset end)
    {
        lock (gate) return series.GetValueOrDefault((market,"Groww"))?.Receipts?.Inspect(end);
    }

    // Preserve a qualified primary. Recover only a whole five-minute native
    // window, never select individual minutes by direction or add denominators.
    private static PressureWindow? GrowwWindow(Series? stream, DateTimeOffset end)
    {
        var regular = stream?.Closed(end,"Groww");
        if (regular?.QualifiedAt(end) == true) return regular;
        var alternative = stream?.Receipts?.Closed(end,"Groww");
        return alternative?.QualifiedAt(end) == true ? alternative : regular;
    }
}
