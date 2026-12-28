using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Infrastructure.MarketData;

// Fixed equity volume panel for Nifty peer-turn absorption.
// The first five are HDFC Bank, ICICI Bank, SBI, Axis and Kotak. The rest are
// Reliance, Infosys, TCS, L&T and Bharti Airtel. No stock is ever an order target.
internal sealed class PeerTurnVolumeCache(TimeProvider clock, NiftyDecisionFeed? wake = null)
{
    internal static readonly IReadOnlyList<string> Keys = Array.AsReadOnly<string>(
        ["NSE_EQ|INE040A01034", "NSE_EQ|INE090A01021", "NSE_EQ|INE062A01020",
         "NSE_EQ|INE238A01034", "NSE_EQ|INE237A01036", "NSE_EQ|INE002A01018",
         "NSE_EQ|INE009A01021", "NSE_EQ|INE467B01029", "NSE_EQ|INE018A01030", "NSE_EQ|INE397D01024"]);

    private readonly Lock sync = new();
    // A last exchange print can provide a close, never a volume observation.
    private readonly Dictionary<string,(DateTimeOffset Time,decimal Price)> prints = new();
    private DateTimeOffset waitingOpen;
    private TaskCompletionSource? waiting;

    // Snapshot closes can supplement Sensex price reads only. Never insert them
    // into the Nifty volume series, or resurrect a socket reading after reset.
    internal sealed record Request(long Generation, DateTimeOffset End, HashSet<string> Missing,
        bool FinalOnly = false)
    {
        internal DateTimeOffset Deadline => FinalOnly ? End.AddMinutes(1) : End.AddSeconds(1);
    }
    private long generation;
    private DateTimeOffset repairMinute;
    private long repairGeneration;

    // Option batches normally supply these closes. A fully ready option strip
    // must not turn off the stock fallback. Two paced, shared reads at most;
    // neither the entry lane nor the stock socket waits on the HTTP request.
    internal async Task RecoverClosesAsync(DateTimeOffset end, Func<Request,CancellationToken,Task> read,
        CancellationToken token)
    {
        long version;
        lock (sync)
        {
            if (end < repairMinute || end == repairMinute && generation == repairGeneration ||
                clock.GetUtcNow() < end || clock.GetUtcNow() >= end.AddSeconds(1)) return;
            repairMinute = end;
            version = repairGeneration = generation;
        }
        try
        {
            foreach (int slot in new[] { 175, 565 })
            {
                var delay = end.AddMilliseconds(slot) - clock.GetUtcNow();
                if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token);
                token.ThrowIfCancellationRequested();
                var left = end.AddMilliseconds(925) - clock.GetUtcNow();
                if (left <= TimeSpan.Zero || RequestMissing(end, finalOnly: true) is not { } request ||
                    request.Generation != version) return;
                using var timeout = new CancellationTokenSource(left < TimeSpan.FromMilliseconds(350)
                    ? left : TimeSpan.FromMilliseconds(350), clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
                try { await read(request, linked.Token).WaitAsync(linked.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested) { }
                if (clock.GetUtcNow() >= end.AddMilliseconds(565)) return;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or InvalidDataException or
            TradingSystem.Application.Broker.GrowwApiException or System.Text.Json.JsonException or InvalidOperationException
            or TimeoutException or FormatException or OverflowException)
        {
            // Keep waiting for the existing native stream; never synthesize a close.
        }
    }
    // Exact, final stock closes only. Never convert a last print into history
    // or populate Nifty's independent volume/absorption samples from this map.
    private readonly Dictionary<(string Key, DateTimeOffset Open),decimal> recovered = new();
    internal void ResetPrints()
    {
        lock (sync) { prints.Clear(); recovered.Clear(); generation++; }
    }

    internal Request? RequestMissing(DateTimeOffset end, bool finalOnly = false)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            var open = end.AddMinutes(-1);
            if (end.Ticks % TimeSpan.TicksPerMinute != 0 || !IndexEntrySession.Regular(open) ||
                now < end || now >= (finalOnly ? end.AddMinutes(1) : end.AddSeconds(1))) return null;
            var missing = Keys.Where(k => !volumes[k].ContainsKey(open) && Latest(k,open) <= 0)
                .ToHashSet(StringComparer.Ordinal);
            return missing.Count == 0 ? null : new(generation,end,missing,finalOnly);
        }
    }

    internal void Supply(Request request, string key, decimal close, DateTimeOffset? trade = null)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow();
            var open = request.End.AddMinutes(-1);
            if (request.Generation != generation || now < request.End || now >= request.Deadline ||
                request.FinalOnly && trade.HasValue ||
                !request.Missing.Contains(key) || !volumes.TryGetValue(key,out var series) ||
                series.ContainsKey(open) || close <= 0) return;
            if (trade is { } stamp)
            {
                if (stamp < open || stamp >= request.End || Latest(key,open) > 0) return;
                Print(key, stamp, close, now);
                return;
            }
            // Exact prev_ohlc from a request started after the boundary.
            if (recovered.TryGetValue((key, open),out var prior) && prior != close)
                close = 0;
            recovered[(key, open)] = close;
            foreach (var old in recovered.Keys.Where(k => k.Open < open.AddMinutes(-15)).ToArray())
                recovered.Remove(old);
            SignalIfReady(open);
        }
    }

    internal void Print(string key, DateTimeOffset at, decimal price, DateTimeOffset? published = null)
    {
        var now = clock.GetUtcNow();
        var observed = published ?? at;
        var end = NiftyClosedMinuteRefresh.CloseAt(at).AddMinutes(1);
        if (price <= 0 || at > observed || observed > now || now - observed > TimeSpan.FromSeconds(2) ||
            observed < end.AddSeconds(-2) || observed >= end.AddSeconds(1) || !IndexEntrySession.Regular(at)) return;
        lock (sync)
            if (volumes.ContainsKey(key) && (!prints.TryGetValue(key, out var prior) || prior.Time < at))
            {
                prints[key] = (at, price);
                SignalIfReady(end.AddMinutes(-1));
            }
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
                SignalIfReady(open);
                return prior.Volume == volume;
            }
            series[open] = new(volume, close > 0 ? close : null);
            if (series.Count > Math.Max(18,PeerTurnAbsorptionPolicy.Minutes)) series.Remove(series.Keys.Min());
            SignalIfReady(open);
            return true;
        }
    }

    private static readonly string[] Symbols =
        ["hdfcbank","icicibank","sbin","axisbank","kotakbank","reliance","infy","tcs","lt","bhartiartl"];

    internal string[] MissingSymbols(DateTimeOffset open)
    {
        lock (sync) return Symbols.Where((_,i) => Latest(Keys[i],open) <= 0).ToArray();
    }

    private double Latest(string key, DateTimeOffset open)
    {
        if (volumes[key].TryGetValue(open, out var sample))
            return sample.Close is > 0 ? (double)sample.Close.Value : 0;
        var end = open.AddMinutes(1);
        var now = clock.GetUtcNow();
        if (now < end || now >= end.AddMinutes(1)) return 0;
        // Only a timestamp-matched final bar survives the print deadline.
        if (recovered.TryGetValue((key, open),out var row)) return (double)row;
        if (now - end > SensexMinuteCache.Deadline) return 0;
        return prints.TryGetValue(key, out var print) && print.Time >= open && print.Time < end
            ? (double)print.Price : 0;
    }

    // Check and subscribe under the same lock: the final stock can arrive
    // between polling the other inputs and starting the wait.
    internal Task? MissingCloses(DateTimeOffset open)
    {
        lock (sync)
        {
            if (Keys.All(key => Latest(key, open) > 0)) return null;
            if (waitingOpen != open)
            {
                waiting?.TrySetResult();
                waiting = null;
                waitingOpen = open;
            }
            return (waiting ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void SignalIfReady(DateTimeOffset open)
    {
        if (waiting == null || open != waitingOpen || !Keys.All(key => Latest(key, open) > 0)) return;
        waiting.TrySetResult();
        waiting = null;
        if (clock.GetUtcNow() >= open.AddMinutes(1).AddSeconds(1) && clock.GetUtcNow() < open.AddMinutes(2))
            wake?.WakeSensex();
    }

    internal Dictionary<string,double[]> Closes(DateTimeOffset open, int count)
    {
        var result = new Dictionary<string,double[]>();
        lock (sync)
        {
            for (int i = 0; i < Keys.Count; i++)
            {
                var prices = new double[count];
                for (int j = Math.Max(0, count - 16); j < count - 1; j++)
                {
                    var at = open.AddMinutes(j);
                    prices[j] = volumes[Keys[i]].TryGetValue(at, out var sample)
                        ? sample.Close is > 0 ? (double)sample.Close.Value : 0
                        : (double)recovered.GetValueOrDefault((Keys[i], at));
                }
                if (count > 0) prices[^1] = Latest(Keys[i], open.AddMinutes(count - 1));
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
