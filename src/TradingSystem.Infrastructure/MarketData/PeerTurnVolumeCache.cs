using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// Same fixed equity panel as the historical study, not futures trade pressure.
// The first five are HDFC Bank, ICICI Bank, SBI, Axis and Kotak. The rest are
// Reliance, Infosys, TCS, L&T and Bharti Airtel. No stock is ever an order target.
internal sealed class PeerTurnVolumeCache(TimeProvider clock)
{
    internal static readonly IReadOnlyList<string> Keys = Array.AsReadOnly<string>(
        ["NSE_EQ|INE040A01034", "NSE_EQ|INE090A01021", "NSE_EQ|INE062A01020",
         "NSE_EQ|INE238A01034", "NSE_EQ|INE237A01036", "NSE_EQ|INE002A01018",
         "NSE_EQ|INE009A01021", "NSE_EQ|INE467B01029", "NSE_EQ|INE018A01030", "NSE_EQ|INE397D01024"]);

    private readonly Lock sync = new();
    private readonly Dictionary<string, Dictionary<DateTimeOffset,long>> volumes =
        Keys.ToDictionary(k => k, _ => new Dictionary<DateTimeOffset,long>(), StringComparer.Ordinal);

    internal bool Observe(string key, DateTimeOffset open, long volume, DateTimeOffset published)
    {
        var now = clock.GetUtcNow();
        if (volume <= 0 || open.Ticks % TimeSpan.TicksPerMinute != 0 || !IndexEntrySession.Regular(open) ||
            published > now || now - published > TimeSpan.FromSeconds(4) ||
            published - open < TimeSpan.FromMinutes(1) || published - open >= TimeSpan.FromMinutes(2))
            return false;
        lock (sync)
        {
            if (!volumes.TryGetValue(key, out var series)) return false;
            if (series.TryGetValue(open, out var prior))
            {
                // Do not mix conflicting final reports for the same bar.
                if (volume != prior) series[open] = 0;
                return prior == volume;
            }
            series[open] = volume;
            if (series.Count > PeerTurnAbsorptionPolicy.Minutes) series.Remove(series.Keys.Min());
            return true;
        }
    }

    internal readonly record struct Reading(bool Rejected, int Count, int First, int Last)
    {
        internal string Reason => FormattableString.Invariant(
            $"Peer-turn absorption: {(Rejected ? "failed break" : "clear")}; heavy volume {First}/{Count}, {Last}/{Count} across the final two minutes.");
    }

    internal Reading? Read(string market, string route, IReadOnlyList<StrategyPriceBar> bars, Direction direction)
    {
        var count = (market, route) switch
        {
            ("nifty", NiftyPeerTurnEntryPolicy.Id) => PeerTurnAbsorptionPolicy.Leaders,
            ("bank-nifty", BankNiftyEntrySelectionPolicy.RepeatedPeerTurn) => PeerTurnAbsorptionPolicy.Banks,
            _ => 0
        };
        if (count == 0 || bars.Count < 5) return null;
        var end = bars[^1].OpenTimeUtc.AddMinutes(1);
        var now = clock.GetUtcNow();
        if (now < end || now - end >= TimeSpan.FromMinutes(1)) return null;
        int first = 0, last = 0;
        lock (sync)
        {
            for (var i = 0; i < count; i++)
            {
                var series = volumes[Keys[i]];
                decimal sum = 0;
                for (var j = PeerTurnAbsorptionPolicy.Minutes; j > 0; j--)
                {
                    if (!series.TryGetValue(end.AddMinutes(-j), out var v) || v <= 0) return null;
                    if (j > 2) sum += v;
                    else if (v * 8m >= sum * 1.5m)
                    {
                        if (j == 2) first++;
                        else last++;
                    }
                }
            }
        }
        return new(PeerTurnAbsorptionPolicy.Rejected(bars, direction, end, count, first, last), count, first, last);
    }
}
