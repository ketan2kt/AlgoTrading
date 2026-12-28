using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomatedPaperTradingService
{
    internal sealed record MomentumEntry(StrategySignal Signal, Guid Contract);

    internal sealed record MomentumPair(NiftyMomentumPolicy.Peer Peer, NiftyMomentumPolicy.Pair Prices,
        decimal Strike, DateOnly Expiry, Guid Call, Guid Put, string CallSymbol, string PutSymbol,
        GrowwHistoricalCandles Calls, GrowwHistoricalCandles Puts, string PeerSource);
    internal sealed record MomentumLoad(MomentumPair? Pair, string? Error, bool PeerPending = false);

    // Starts while the regular chart is still reading session data. This
    // scope cannot touch the decision context, the order path or cycle logs.
    internal async Task<MomentumLoad> LoadMomentumAsync(DateTimeOffset end, StrategyPriceBar[] bars,
        PeerTurnSessionRanges.Reference ranges, NiftyMomentumPolicy.Reference basis, string source,
        int onsets, int pullbacks, NiftyOptionWindow window, CancellationToken token)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var sensexSource = paperDataSource?.GetSource("SENSEX") ?? "Groww";
            DateTimeOffset[] times = [ranges.Open, end.AddMinutes(-16), end.AddMinutes(-6),
                end.AddMinutes(-5), end.AddMinutes(-1)];
            var peers = await db.Candles.AsNoTracking().Where(c => c.IntervalSeconds == 60 &&
                times.Contains(c.OpenTimeUtc) && (c.InstrumentId == ranges.Sensex && c.Source == sensexSource))
                .Select(c => new { c.InstrumentId, c.OpenTimeUtc, c.Open, c.Close }).ToArrayAsync(token);
            if (peers.Select(p => (p.InstrumentId, p.OpenTimeUtc)).Distinct().Count() != 5 || peers.Length != 5)
                return new(null, "Incomplete synchronized peer candles", true);
            NiftyMomentumPolicy.Peer Peer(Guid id, decimal range)
            {
                var p = peers.Where(x => x.InstrumentId == id).OrderBy(x => x.OpenTimeUtc).ToArray();
                return new(p[0].Open, p[2].Close, p[1].Close, p[4].Close, p[3].Open, range);
            }
            var sensex = Peer(ranges.Sensex, ranges.SensexRange);
            if (!NiftyMomentumPolicy.NeedsPair(bars, basis, sensex, onsets, pullbacks))
                return new(null, null);
            var tradeDate = DateOnly.FromDateTime(end.UtcDateTime);
            var through = tradeDate.AddDays(Math.Min(8, options.Value.MaximumOptionDaysToExpiry));
            var strike = Math.Round(bars[^1].Close / 50m, MidpointRounding.AwayFromZero) * 50m;
            var contracts = await db.Instruments.AsNoTracking().Where(x => x.Exchange == "NSE" &&
                x.IsActive && x.TradingSymbol.StartsWith("NIFTY") && x.Segment == InstrumentSegment.FuturesAndOptions &&
                x.StrikePrice == strike && x.ExpiryDate > tradeDate && x.ExpiryDate <= through &&
                (x.Type == InstrumentType.CallOption || x.Type == InstrumentType.PutOption))
                .OrderBy(x => x.ExpiryDate).Select(x => new { x.Id, x.Type, x.ExpiryDate, x.GrowwSymbol })
                .ToArrayAsync(token);
            if (contracts.Length == 0) return MissingPair("No ATM contract");
            var expiry = contracts[0].ExpiryDate!.Value;
            var pair = contracts.Where(x => x.ExpiryDate == expiry).ToArray();
            if (pair.Length != 2 || pair[0].Type == pair[1].Type || pair.Any(x => string.IsNullOrWhiteSpace(x.GrowwSymbol)))
                return MissingPair("No unique matched ATM pair");
            var call = pair.Single(x => x.Type == InstrumentType.CallOption);
            var put = pair.Single(x => x.Type == InstrumentType.PutOption);
            var gateway = PaperMarketDataGateway.Resolve(scope.ServiceProvider);
            var legs = await Task.WhenAll(
                window.ReadAsync(gateway, call.Id, call.GrowwSymbol!, false, token),
                window.ReadAsync(gateway, put.Id, put.GrowwSymbol!, false, token));
            if (legs[0] is not { } calls || legs[1] is not { } puts ||
                Leg(calls, source, end) is not { } ce || Leg(puts, source, end) is not { } pe)
                return MissingPair("Missing or late matching premiums");
            var prices = new NiftyMomentumPolicy.Pair(ce.Close, pe.Close, ce.Before, pe.Before,
                expiry.DayNumber - tradeDate.DayNumber);
            token.ThrowIfCancellationRequested();
            return new(new(sensex, prices, strike, expiry, call.Id, put.Id, call.GrowwSymbol!,
                put.GrowwSymbol!, calls, puts, sensexSource), null);
        }
        catch (Exception e) when (NiftyOptionWindow.Recoverable(e))
        { return MissingPair(e.GetType().Name); }

        static MomentumLoad MissingPair(string reason) => new(null, reason);
    }

    internal async Task<MomentumEntry?> ReadMomentumAsync(Task<MomentumLoad> preload,
        StrategyEvaluationContext context, StrategyPriceBar[] bars, PeerTurnSessionRanges.Reference ranges,
        NiftyMomentumPolicy.Reference basis, string source, int onsets, int pullbacks, NiftyOptionWindow window,
        NiftyEntryPremium entryPremium, CancellationToken token, CancellationToken stopping)
    {
        try
        {
            // The read budget limits I/O, not the lifetime of an already
            // completed pair. Still reject a changed source or a new minute.
            stopping.ThrowIfCancellationRequested();
            var data = preload.IsCompletedSuccessfully ? await preload : await preload.WaitAsync(token);
            if (data.PeerPending)
            {
                token.ThrowIfCancellationRequested();
                data = await LoadMomentumAsync(context.ObservedAtUtc, bars, ranges, basis, source, onsets, pullbacks, window, token)
                    .WaitAsync(token);
            }
            stopping.ThrowIfCancellationRequested();
            if (data.Error != null) cycleInputs["niftyMomentum"] = data.Error;
            if (data.Pair is not { } p) return null;
            if (source != DataSource || timeProvider.GetUtcNow() >= context.ObservedAtUtc.AddMinutes(1) ||
                p.PeerSource != (paperDataSource?.GetSource("SENSEX") ?? "Groww"))
            {
                cycleInputs["niftyMomentum"] = "Momentum expired or feed changed";
                return null;
            }
            entryPremium.Remember(p.CallSymbol, p.Calls);
            entryPremium.Remember(p.PutSymbol, p.Puts);
            var signal = NiftyMomentumPolicy.Evaluate(context, bars, basis, p.Peer, p.Prices,
                onsets, pullbacks);
            cycleInputs["niftyMomentum"] = new { route = signal?.StrategyId, strike = p.Strike,
                expiry = p.Expiry, prices = p.Prices, source };
            return signal is null ? null : new(signal, signal.Direction == Direction.Buy ? p.Call : p.Put);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            cycleInputs["niftyMomentum"] = "Momentum read deadline";
            return null;
        }
        finally { cycleInputs["momentumHistory"] = window.Metrics; }
    }

    internal static (decimal Close, decimal? Before)? Leg(GrowwHistoricalCandles leg, string source, DateTimeOffset end)
    {
        if (leg.Source != source || leg.IntervalInMinutes != 1) return null;
        decimal? Mark(int offset)
        {
            var matches = leg.Candles.Where(c =>
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(c.SourceTimestamp) == end.AddMinutes(-offset)).ToArray();
            if (matches.Length != 1) return null;
            var b = matches[0];
            return b.Volume > 0 && b.Low > 0 && b.Low <= Math.Min(b.Open, b.Close) &&
                b.High >= Math.Max(b.Open, b.Close) ? b.Close : null;
        }
        return Mark(1) is { } value ? (value, Mark(6)) : null;
    }
}
