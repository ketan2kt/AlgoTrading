using System.Globalization;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class WorkspaceFuturesPressureCache
{
    // Upstox's full futures feed can publish the completed I1 bar while its
    // history endpoint still ends one minute early. Never construct OHLC from
    // sampled trades. The bar cannot contribute a single pressure sample.
    private sealed record NativeBar(DateTimeOffset Open, DateTimeOffset Published,
        GrowwHistoricalCandle Value, bool Confirmed = false, bool Conflict = false);

    private sealed partial class Series
    {
        internal NativeBar? PreviousBar, CurrentBar;

        internal void AcceptBar(DateTimeOffset start, DateTimeOffset publication, GrowwHistoricalCandle bar)
        {
            if (CurrentBar == null || start > CurrentBar.Open)
            {
                PreviousBar = CurrentBar;
                CurrentBar = new(start,publication,bar);
            }
            else if (start == CurrentBar.Open && !CurrentBar.Conflict)
            {
                if (CurrentBar.Value != bar) CurrentBar = CurrentBar with { Conflict = true };
                else if (!CurrentBar.Confirmed && publication > CurrentBar.Published)
                    CurrentBar = CurrentBar with { Confirmed = true };
            }
        }
    }

    internal void ObserveClosedFuture(string symbol, DateTimeOffset start, DateTimeOffset published,
        decimal open, decimal high, decimal low, decimal close, long volume)
    {
        var now = clock.GetUtcNow();
        var end = start.AddMinutes(1);
        if (!InSession(start) || start.Ticks % TimeSpan.TicksPerMinute != 0 ||
            published < end || published > now || now - published > TimeSpan.FromSeconds(4) ||
            now - end > FuturesPressureEntryPolicy.Validity || volume <= 0 ||
            low <= 0 || low > Math.Min(open,close) || high < Math.Max(open,close)) return;
        lock (gate)
        {
            if (!series.TryGetValue(("sensex","Upstox"),out var feed) || feed.Contract != symbol ||
                feed.Date != start.ToOffset(India).Date) return;
            feed.AcceptBar(start,published,new(Stamp(start),open,high,low,close,volume,null));
        }
    }

    private static string Stamp(DateTimeOffset at) =>
        at.ToOffset(India).ToString("yyyy-MM-dd'T'HH:mm:ss",CultureInfo.InvariantCulture);

    internal GrowwHistoricalCandles SupplyMissingFuture(string symbol, DateTimeOffset expected,
        GrowwHistoricalCandles history)
    {
        var elapsed = clock.GetUtcNow() - expected.AddMinutes(1);
        if (history is not { Source: "Upstox", IntervalInMinutes: 1 } || elapsed < TimeSpan.Zero ||
            elapsed > FuturesPressureEntryPolicy.Validity || history.Candles.Count == 0) return history;
        lock (gate)
        {
            if (!series.TryGetValue(("sensex","Upstox"),out var feed) || feed.Contract != symbol ||
                feed.CurrentBar is not { Confirmed: true, Conflict: false } bar || bar.Open != expected ||
                feed.PreviousBar is not { Confirmed: true, Conflict: false } prior ||
                prior.Open != expected.AddMinutes(-1)) return history;
            // Verify timestamp, price scale and volume units against the
            // immediately preceding native history. No cross-provider splicing.
            if (history.Candles[^1] with { OpenInterest = null } != prior.Value ||
                history.Candles.Any(c => c.SourceTimestamp == bar.Value.SourceTimestamp)) return history;
            return history with { Candles = [.. history.Candles,bar.Value], ClosingPrice = bar.Value.Close };
        }
    }
}
