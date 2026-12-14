using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class MultiMarketPaperTradingService
{
    private sealed record EarlyPeerEvidence(DateTimeOffset End, Direction Side, string NiftyFeed, string BankFeed,
        string SensexFeed, int? Falling, decimal? PreviousNet);

    // Two processes can both read an empty ledger. A single key, independent of
    // side, makes the second position + audit transaction fail atomically.
    internal static Guid PeerSessionKey(string market, DateTimeOffset end) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"early-peer:{market}:{end.UtcDateTime:yyyyMMdd}"))).AsSpan(0,16));

    private bool StillCurrent(EarlyPeerEvidence evidence)
    {
        var now = timeProvider.GetUtcNow();
        return now >= evidence.End && now < evidence.End.AddMinutes(1) &&
            evidence.NiftyFeed == PaperDataSource.Of(gateway,"nifty") &&
            evidence.BankFeed == PaperDataSource.Of(gateway,"bank-nifty") &&
            evidence.SensexFeed == PaperDataSource.Of(gateway,"sensex") &&
            (evidence.Falling is null || peerVolumes?.FallingBanks(evidence.End) == evidence.Falling);
    }

    private async Task<EarlyPeerEvidence?> ReadEarlyPeerAsync(TradingDbContext db, string market,
        string source, StrategyPriceBar[] bars, Direction side, CancellationToken token)
    {
        var bank = market == "bank-nifty";
        var end = bars[^1].OpenTimeUtc.AddMinutes(1);
        var start = bars[0].OpenTimeUtc;
        var now = timeProvider.GetUtcNow();
        if (now < end || now >= end.AddMinutes(1)) return null;
        // One lane per market. Never delay protection or wait on a broker request.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        var ct = budget.Token;
        try
        {
            var marker = PeerSessionKey(market,end);
            if (await db.MarketStrategyAudits.AsNoTracking().AnyAsync(a => a.Id == marker, ct)) return null;

            decimal? net = null;
            if (!bank)
            {
                net = await db.MarketPaperPositions.AsNoTracking().Where(p => p.Market == market &&
                        p.OpenedAtUtc >= start && p.ClosedAtUtc < end && p.Status != "Active" &&
                        !p.Strategy.StartsWith("Hero Zero|") && !p.Strategy.StartsWith("Expansion Pair|") &&
                        !p.Strategy.StartsWith("PaperOnly|Pyramid|"))
                    .OrderByDescending(p => p.ClosedAtUtc).ThenByDescending(p => p.OpenedAtUtc)
                    .Select(p => (decimal?)p.RealisedPnl).FirstOrDefaultAsync(ct);
                if (net is not > 0) return null;
            }

            var n = PaperDataSource.Of(gateway,"nifty");
            var b = PaperDataSource.Of(gateway,"bank-nifty");
            var s = PaperDataSource.Of(gateway,"sensex");
            if (source != (bank ? b : s)) return null;
            var other = bank ? "SENSEX" : "BANKNIFTY";
            var exchange = bank ? "BSE" : "NSE";
            var otherFeed = bank ? s : b;
            var ids = await db.Instruments.AsNoTracking().Where(x => x.IsActive && x.Type == InstrumentType.Index &&
                (x.TradingSymbol == "NIFTY" && x.Exchange == "NSE" ||
                 x.TradingSymbol == other && x.Exchange == exchange))
                .Select(x => new { x.Id,x.TradingSymbol }).Take(3).ToListAsync(ct);
            if (ids.Count != 2 || ids[0].TradingSymbol == ids[1].TradingSymbol) return null;
            var niftyId = ids.Single(x => x.TradingSymbol == "NIFTY").Id;
            var peerId = ids.Single(x => x.TradingSymbol == other).Id;
            var rows = await db.Candles.AsNoTracking().Where(c => c.IntervalSeconds == 60 &&
                    c.OpenTimeUtc >= start && c.OpenTimeUtc < end &&
                    (c.InstrumentId == niftyId && c.Source == n || c.InstrumentId == peerId && c.Source == otherFeed))
                .OrderBy(c => c.OpenTimeUtc).Select(c => new { c.InstrumentId, c.OpenTimeUtc,c.Open,c.High,c.Low,c.Close })
                .ToArrayAsync(ct);
            var falling = bank ? peerVolumes?.FallingBanks(end) : null;
            if (rows.Length != 2*bars.Length || bank && falling == null)
            {
                // One bounded second look via the existing entry cadence, not
                // a wait or an extra broker call. Never replay a stale minute.
                if (timeProvider.GetUtcNow() < end.AddSeconds(20) && peerRetry.GetValueOrDefault(market) != end)
                {
                    peerRetry[market] = end;
                    lastEvaluated.TryRemove(market,out _);
                }
                return null;
            }
            StrategyPriceBar[] Series(Guid id) => rows.Where(c => c.InstrumentId == id)
                .Select(c => new StrategyPriceBar(c.OpenTimeUtc,c.Open,c.High,c.Low,c.Close)).ToArray();
            var matched = bank
                ? EarlyPeerEntryPolicy.BankPeers(Series(niftyId),Series(peerId),end,falling)
                : EarlyPeerEntryPolicy.SensexPeers(Series(niftyId),Series(peerId),bars,end,side);
            var result = new EarlyPeerEvidence(end,side,n,b,s,falling,net);
            return matched && StillCurrent(result) ? result : null;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is DbException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string,DateTimeOffset> peerRetry = new();

    // Save in the same transaction as the position. Keep its normal management
    // strategy name so that exits, live mirroring and cooldowns remain identical.
    private static void RecordEarlyPeer(TradingDbContext db, MarketPaperPosition position,
        EarlyPeerEvidence evidence, decimal confidence)
    {
        var route = evidence.Falling.HasValue ? EarlyPeerEntryPolicy.BankRoute : EarlyPeerEntryPolicy.SensexRoute;
        db.MarketStrategyAudits.Add(new(PeerSessionKey(position.Market,evidence.End),position.Market,position.UnderlyingInstrumentId,
            evidence.End.AddMinutes(-1),EarlyPeerEntryPolicy.Opened,confidence,
            JsonSerializer.Serialize(new { positionId = position.Id, route, side = evidence.Side.ToString(), evidence })));
    }
}
