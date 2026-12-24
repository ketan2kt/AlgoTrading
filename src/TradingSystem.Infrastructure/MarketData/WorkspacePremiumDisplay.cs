using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

// Reuse the dated master and display socket. No catalog or DB work on a quote,
// valuation, strategy or order path. Never displace a held contract.
internal sealed class WorkspacePremiumDisplay(IServiceScopeFactory scopes, IWorkspaceIndexQuoteSink spots,
    TimeProvider clock)
{
    internal sealed record Leg(string Key, GrowwQuoteRequest Request);
    internal sealed record Pair(DateOnly Expiry, decimal Strike, Leg Call, Leg Put);
    private sealed record Strip(DateOnly Date, decimal Centre, Pair[] Pairs, DateTimeOffset Loaded);
    private readonly ConcurrentDictionary<string, Strip> strips = new();
    private readonly ConcurrentDictionary<string, Pair> selected = new();

    internal sealed record Selection(Pair Pair, WorkspaceIndexQuote Spot)
    {
        internal bool Include(List<(string Key, GrowwQuoteRequest Request)> active)
        {
            if (active.Count > 98 || Pair.Call.Key == Pair.Put.Key || Pair.Call.Request == Pair.Put.Request)
                return false;
            foreach (var leg in new[] { Pair.Call, Pair.Put })
                if (active.Any(x => (x.Key == leg.Key) != (x.Request == leg.Request))) return false;
            active.Add((Pair.Call.Key, Pair.Call.Request));
            active.Add((Pair.Put.Key, Pair.Put.Request));
            return true;
        }

        internal WorkspacePremiumPair? Sample(WorkspaceOptionStreamCache? stream, DateTimeOffset now)
        {
            if (stream == null || !stream.Active().TryGetValue(Pair.Call.Key, out var call) ||
                !stream.Active().TryGetValue(Pair.Put.Key, out var put) ||
                call != Pair.Call.Request || put != Pair.Put.Request) return null;
            var ce = stream.Read(call, now, now.AddSeconds(-4));
            var pe = stream.Read(put, now, now.AddSeconds(-4));
            if (ce == null || pe == null) return null;
            DateTimeOffset[] times = [Spot.SourceAtUtc, ce.Source, pe.Source];
            var min = times.Min();
            var max = times.Max();
            return max > now || now - min > TimeSpan.FromSeconds(4) || max - min > TimeSpan.FromSeconds(2)
                ? null : new(Pair.Expiry, Pair.Strike, Spot.Price, ce.Price, pe.Price, min, max);
        }
    }

    private static decimal Step(string market) => market == "nifty" ? 50m : 100m;
    private static DateOnly Date(DateTimeOffset now) => DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromMinutes(330)).Date);
    private WorkspaceIndexQuote? Current(string market, DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromMinutes(330)).TimeOfDay;
        if (local < new TimeSpan(9,15,0) || local >= new TimeSpan(15,30,0)) return null;
        var q = spots.Read(market);
        return q?.Market == market && q.Price > 0 && q.SourceAtUtc <= q.ReceivedAtUtc &&
            q.ReceivedAtUtc <= now && now - q.SourceAtUtc <= TimeSpan.FromSeconds(4) ? q : null;
    }

    internal Selection? ForDisplay(string market, DateTimeOffset now)
    {
        if (!strips.TryGetValue(market, out var strip) || strip.Date != Date(now) ||
            now - strip.Loaded > TimeSpan.FromMinutes(10) || Current(market, now) is not { } spot) return null;
        var pair = strip.Pairs.MinBy(p => Math.Abs(p.Strike - spot.Price));
        if (pair == null || Math.Abs(pair.Strike - spot.Price) > Step(market)) return null;
        // Don't continually resubscribe or reset the comparison at a strike midpoint.
        var stable = selected.AddOrUpdate(market, pair, (_, prior) =>
            strip.Pairs.Contains(prior) && Math.Abs(prior.Strike - spot.Price) <= .75m * Step(market) ? prior : pair);
        return new(stable, spot);
    }

    internal async Task RefreshAsync(UpstoxPaperDataClient catalog, CancellationToken token)
    {
        foreach (var market in new[] { "nifty", "sensex" })
        {
            var now = clock.GetUtcNow();
            var day = Date(now);
            if (Current(market, now) is not { } spot) continue;
            var step = Step(market);
            if (strips.TryGetValue(market, out var old) && old.Date == day &&
                now - old.Loaded < TimeSpan.FromMinutes(5) && Math.Abs(old.Centre - spot.Price) < 2 * step &&
                old.Pairs.Any(p => Math.Abs(p.Strike - spot.Price) <= step)) continue;
            var exchange = market == "nifty" ? "NSE" : "BSE";
            var prefix = market == "nifty" ? "NIFTY" : "SENSEX";
            var until = day.AddDays(10);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.Database.SetCommandTimeout(2);
            var rows = await db.Instruments.AsNoTracking().Where(i => i.IsActive && i.Exchange == exchange &&
                i.Segment == InstrumentSegment.FuturesAndOptions && i.TradingSymbol.StartsWith(prefix) &&
                i.ExpiryDate > day && i.ExpiryDate <= until && i.LotSize > 0 &&
                (i.Type == InstrumentType.CallOption || i.Type == InstrumentType.PutOption) &&
                i.StrikePrice >= spot.Price - 4 * step && i.StrikePrice <= spot.Price + 4 * step).ToArrayAsync(token);
            var pairs = rows.Select(i => (Instrument: i, Key: catalog.CachedOptionKey(i)))
                .Where(x => x.Key != null).GroupBy(x => (x.Instrument.ExpiryDate, x.Instrument.StrikePrice))
                .Where(g => g.Count() == 2 && g.Select(x => x.Instrument.Type).Distinct().Count() == 2)
                .Select(g => new Pair(g.Key.ExpiryDate!.Value, g.Key.StrikePrice!.Value,
                    Make(g.Single(x => x.Instrument.Type == InstrumentType.CallOption)),
                    Make(g.Single(x => x.Instrument.Type == InstrumentType.PutOption))))
                .OrderBy(p => p.Expiry).ThenBy(p => p.Strike).ToArray();
            strips[market] = new(day, spot.Price, pairs.TakeWhile(p => p.Expiry == pairs[0].Expiry).ToArray(), now);
            Leg Make((Instrument Instrument, string? Key) x) => new(x.Key!, new(exchange, "FNO", x.Instrument.TradingSymbol));
        }
    }
}
