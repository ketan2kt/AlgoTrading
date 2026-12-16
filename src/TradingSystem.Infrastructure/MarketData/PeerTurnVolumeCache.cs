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
            if (series.Count > Math.Max(12,PeerTurnAbsorptionPolicy.Minutes)) series.Remove(series.Keys.Min());
            return true;
        }
    }

    internal readonly record struct Reading(bool Rejected, int Count, int First, int Last)
    {
        internal string Reason => FormattableString.Invariant(
            $"Peer-turn absorption: {(Rejected ? "failed break" : "clear")}; heavy volume {First}/{Count}, {Last}/{Count} across the final two minutes.");
    }

    // Independent breadth, never inferred transaction volume. Require the
    // same names to confirm over both one and five completed minutes.
    internal readonly record struct MissingBar(string Symbol, DateTimeOffset EndUtc, string Cause);
    private static readonly string[] Symbols =
        ["HDFCBANK", "ICICIBANK", "SBIN", "AXISBANK", "KOTAKBANK", "RELIANCE", "INFY", "TCS", "LT", "BHARTIARTL"];

    internal (int Votes, int Core)? SensexVotes(DateTimeOffset end, int direction, out MissingBar? missing)
    {
        missing = null;
        var now = clock.GetUtcNow();
        if (direction is not (-1 or 1) || now < end || now - end > FuturesPressureEntryPolicy.Validity) return null;
        int votes = 0, core = 0;
        lock (sync)
        {
            for (var i = 0; i < Keys.Count; i++)
            {
                var series = volumes[Keys[i]];
                for (var j = 1; j <= 6; j++)
                {
                    var open = end.AddMinutes(-j);
                    var found = series.TryGetValue(open, out var bar);
                    if (found && bar is { Volume: > 0, Close: > 0 }) continue;
                    missing = new(Symbols[i], open.AddMinutes(1), !found ? "MissingStockBar" :
                        bar.Close == null && bar.Volume > 0 ? "MissingStockClose" : "ConflictingStockBar");
                    return null;
                }
                var latest = series[end.AddMinutes(-1)].Close!.Value;
                if (Math.Sign(latest - series[end.AddMinutes(-2)].Close!.Value) != direction ||
                    Math.Sign(latest - series[end.AddMinutes(-6)].Close!.Value) != direction) continue;
                votes++;
                if (i is 0 or 1 or 5) core++; // HDFC Bank, ICICI Bank, Reliance
            }
        }
        return (votes, core);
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
