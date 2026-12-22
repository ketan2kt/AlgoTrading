using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// Fixed equity volume panel for Nifty peer-turn absorption.
// The first five are HDFC Bank, ICICI Bank, SBI, Axis and Kotak. The rest are
// Reliance, Infosys, TCS, L&T and Bharti Airtel. No stock is ever an order target.
internal sealed class PeerTurnVolumeCache(TimeProvider clock)
{
    internal static readonly IReadOnlyList<string> Keys = Array.AsReadOnly<string>(
        ["NSE_EQ|INE040A01034", "NSE_EQ|INE090A01021", "NSE_EQ|INE062A01020",
         "NSE_EQ|INE238A01034", "NSE_EQ|INE237A01036", "NSE_EQ|INE002A01018",
         "NSE_EQ|INE009A01021", "NSE_EQ|INE467B01029", "NSE_EQ|INE018A01030", "NSE_EQ|INE397D01024"]);

    private readonly Lock sync = new();
    // A last exchange print can provide a close, never a volume observation.
    private readonly Dictionary<string,(DateTimeOffset Time,decimal Price)> prints = new();

    internal void ResetPrints() { lock (sync) prints.Clear(); }

    internal void Print(string key, DateTimeOffset at, decimal price, DateTimeOffset? published = null)
    {
        var now = clock.GetUtcNow();
        var observed = published ?? at;
        var end = NiftyClosedMinuteRefresh.CloseAt(at).AddMinutes(1);
        if (price <= 0 || at > observed || observed > now || now - observed > TimeSpan.FromSeconds(2) ||
            observed < end.AddSeconds(-2) || observed >= end.AddSeconds(1) || !IndexEntrySession.Regular(at)) return;
        lock (sync)
            if (volumes.ContainsKey(key) && (!prints.TryGetValue(key, out var prior) || prior.Time < at))
                prints[key] = (at, price);
    }
    private readonly record struct Sample(long Volume, decimal? Close);
    private readonly Dictionary<string, Dictionary<DateTimeOffset,Sample>> volumes =
        Keys.ToDictionary(k => k, _ => new Dictionary<DateTimeOffset,Sample>(), StringComparer.Ordinal);

    internal bool Observe(string key, DateTimeOffset open, long volume, DateTimeOffset published,
        decimal? close = null)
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
                if (volume != prior.Volume) series[open] = default;
                else if (close > 0 && prior.Close != close)
                    series[open] = new(volume, prior.Close is null ? close : 0m);
                return prior.Volume == volume;
            }
            series[open] = new(volume, close > 0 ? close : null);
            if (series.Count > Math.Max(18,PeerTurnAbsorptionPolicy.Minutes)) series.Remove(series.Keys.Min());
            return true;
        }
    }

    private static readonly string[] Symbols =
        ["hdfcbank","icicibank","sbin","axisbank","kotakbank","reliance","infy","tcs","lt","bhartiartl"];

    internal Dictionary<string,double[]> Closes(DateTimeOffset open, int count)
    {
        var result = new Dictionary<string,double[]>();
        lock (sync)
        {
            for (int i = 0; i < Keys.Count; i++)
            {
                var prices = new double[count];
                for (int j = Math.Max(0, count - 16); j < count; j++)
                    if (volumes[Keys[i]].TryGetValue(open.AddMinutes(j), out var sample) && sample.Close is > 0)
                        prices[j] = (double)sample.Close.Value;
                if (count > 0 && prices[^1] == 0 && prints.TryGetValue(Keys[i], out var print))
                {
                    var end = open.AddMinutes(count);
                    var now = clock.GetUtcNow();
                    if (now >= end && now - end <= SensexMinuteCache.Deadline &&
                        print.Time < end && print.Time >= end.AddMinutes(-1) &&
                        !volumes[Keys[i]].ContainsKey(end.AddMinutes(-1)))
                        prices[^1] = (double)print.Price;
                }
                result.Add(Symbols[i], prices);
            }
        }
        return result;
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
                    if (!series.TryGetValue(end.AddMinutes(-j), out var sample) || sample.Volume <= 0) return null;
                    var v = sample.Volume;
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
