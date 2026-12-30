using System.Globalization;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// One dated Sensex future supplements minute history only. Reuse the regular
// candle worker's instrument and the existing catalog. No other contract is added.
internal sealed class SensexMinuteCache(TimeProvider clock)
{
    private static readonly TimeSpan India = TimeSpan.FromHours(5.5);
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
    private readonly Lock gate = new();
    private Instrument? instrument;
    private string? symbol;
    private NativeBar? previous, current;

    internal void Track(Instrument? future)
    {
        lock (gate) instrument = future;
    }

    internal Instrument? TrackedFuture(DateTimeOffset end)
    {
        lock (gate)
        {
            var date = DateOnly.FromDateTime(end.ToOffset(India).Date);
            return instrument is { IsActive: true, Exchange: "BSE", Type: InstrumentType.Future,
                GrowwSymbol: not null, ExpiryDate: { } expiry } && expiry >= date &&
                instrument.TradingSymbol == "SENSEX" + expiry.ToString("yyMMM", CultureInfo.InvariantCulture)
                    .ToUpperInvariant() + "FUT" ? instrument : null;
        }
    }

    internal (string Key, string Symbol)? Subscription(UpstoxPaperDataClient catalog)
    {
        Instrument? future;
        lock (gate) future = instrument;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(India).Date);
        if (future is not { IsActive: true, Exchange: "BSE", Type: InstrumentType.Future } ||
            future.LotSize <= 0 || future.ExpiryDate is not { } expiry || expiry < today ||
            future.TradingSymbol != "SENSEX" + expiry.ToString("yyMMM", CultureInfo.InvariantCulture).ToUpperInvariant() + "FUT" ||
            catalog.CachedDerivativeKey(future) is not { } key) return null;
        return (key, future.TradingSymbol);
    }

    internal void Reset(string? contract = null)
    {
        lock (gate)
        {
            symbol = contract;
            previous = current = null;
        }
    }

    // Upstox's full futures feed can publish the completed I1 bar while its
    // history endpoint still ends one minute early. Never construct OHLC from
    // sampled trades. Require matching publications and an aligned prior bar.
    private sealed record NativeBar(DateTimeOffset Open, DateTimeOffset Published,
        GrowwHistoricalCandle Value, bool Confirmed = false, bool Conflict = false);

    internal void ObserveClosedFuture(string symbol, DateTimeOffset start, DateTimeOffset published,
        decimal open, decimal high, decimal low, decimal close, long volume)
    {
        var now = clock.GetUtcNow();
        var end = start.AddMinutes(1);
        var local = start.ToOffset(India);
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            local.TimeOfDay < new TimeSpan(9, 15, 0) || local.TimeOfDay >= new TimeSpan(15, 30, 0) ||
            start.Ticks % TimeSpan.TicksPerMinute != 0 ||
            published < end || published > now || now - published > TimeSpan.FromSeconds(4) ||
            now - end > Deadline || volume <= 0 ||
            low <= 0 || low > Math.Min(open,close) || high < Math.Max(open,close)) return;
        lock (gate)
        {
            if (symbol != this.symbol) return;
            var bar = new GrowwHistoricalCandle(Stamp(start), open, high, low, close, volume, null);
            if (current == null || start > current.Open)
            {
                previous = current;
                current = new(start,published,bar);
            }
            else if (start == current.Open && !current.Conflict)
            {
                if (current.Value != bar) current = current with { Conflict = true };
                else if (!current.Confirmed && published > current.Published)
                    current = current with { Confirmed = true };
            }
        }
    }

    private static string Stamp(DateTimeOffset at) =>
        at.ToOffset(India).ToString("yyyy-MM-dd'T'HH:mm:ss",CultureInfo.InvariantCulture);

    internal GrowwHistoricalCandles SupplyMissingFuture(string symbol, DateTimeOffset expected,
        GrowwHistoricalCandles history)
    {
        var elapsed = clock.GetUtcNow() - expected.AddMinutes(1);
        if (history is not { Source: "Upstox", IntervalInMinutes: 1 } || elapsed < TimeSpan.Zero ||
            elapsed > Deadline || history.Candles.Count == 0) return history;
        lock (gate)
        {
            if (symbol != this.symbol ||
                current is not { Confirmed: true, Conflict: false } bar || bar.Open != expected ||
                previous is not { Confirmed: true, Conflict: false } prior ||
                prior.Open != expected.AddMinutes(-1)) return history;
            // Verify timestamp, price scale and volume units against the
            // immediately preceding native history. No cross-provider splicing.
            if (history.Candles[^1] with { OpenInterest = null } != prior.Value ||
                history.Candles.Any(c => c.SourceTimestamp == bar.Value.SourceTimestamp)) return history;
            return history with { Candles = [.. history.Candles,bar.Value], ClosingPrice = bar.Value.Close };
        }
    }
}
