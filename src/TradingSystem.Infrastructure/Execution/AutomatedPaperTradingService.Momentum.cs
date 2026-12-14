using Microsoft.EntityFrameworkCore;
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
    private sealed record MomentumEntry(StrategySignal Signal, Guid Contract);

    private async Task<MomentumEntry?> ReadMomentumAsync(TradingDbContext db, IGrowwReadOnlyGateway gateway,
        StrategyEvaluationContext context, StrategyPriceBar[] bars, PeerTurnSessionRanges.Reference ranges,
        NiftyMomentumPolicy.Reference basis, string source, RebuiltTradeState positions, CancellationToken stopping)
    {
        var end = context.ObservedAtUtc;
        var now = timeProvider.GetUtcNow();
        var deadline = end.AddMinutes(1);
        if (now < end || deadline <= now || source is not ("Groww" or "Upstox")) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(1250, (deadline - now).TotalMilliseconds)));
        var token = timeout.Token;
        try
        {
            var bankSource = paperDataSource?.GetSource("BANKNIFTY") ?? "Groww";
            var sensexSource = paperDataSource?.GetSource("SENSEX") ?? "Groww";
            DateTimeOffset[] times = [ranges.Open, end.AddMinutes(-16), end.AddMinutes(-6),
                end.AddMinutes(-5), end.AddMinutes(-1)];
            var peers = await db.Candles.AsNoTracking().Where(c => c.IntervalSeconds == 60 &&
                times.Contains(c.OpenTimeUtc) && (c.InstrumentId == ranges.Bank && c.Source == bankSource ||
                c.InstrumentId == ranges.Sensex && c.Source == sensexSource))
                .Select(c => new { c.InstrumentId, c.OpenTimeUtc, c.Open, c.Close }).ToArrayAsync(token);
            if (peers.Select(p => (p.InstrumentId, p.OpenTimeUtc)).Distinct().Count() != 10 || peers.Length != 10)
                return Missing("Incomplete synchronized peer candles");
            NiftyMomentumPolicy.Peer Peer(Guid id, decimal range)
            {
                var p = peers.Where(x => x.InstrumentId == id).OrderBy(x => x.OpenTimeUtc).ToArray();
                return new(p[0].Open, p[2].Close, p[1].Close, p[4].Close, p[3].Open, range);
            }
            var bank = Peer(ranges.Bank, ranges.BankRange);
            var sensex = Peer(ranges.Sensex, ranges.SensexRange);
            if (!NiftyMomentumPolicy.NeedsPair(bars, basis, bank, sensex, positions.Onsets, positions.Pullbacks))
                return null;
            var tradeDate = DateOnly.FromDateTime(end.UtcDateTime);
            var through = tradeDate.AddDays(Math.Min(8, options.Value.MaximumOptionDaysToExpiry));
            var strike = Math.Round(context.CurrentPrice / 50m, MidpointRounding.AwayFromZero) * 50m;
            var contracts = await db.Instruments.AsNoTracking().Where(x => x.Exchange == "NSE" &&
                x.IsActive && x.TradingSymbol.StartsWith("NIFTY") && x.Segment == InstrumentSegment.FuturesAndOptions &&
                x.StrikePrice == strike && x.ExpiryDate > tradeDate && x.ExpiryDate <= through &&
                (x.Type == InstrumentType.CallOption || x.Type == InstrumentType.PutOption))
                .OrderBy(x => x.ExpiryDate).Select(x => new { x.Id, x.Type, x.ExpiryDate, x.GrowwSymbol })
                .ToArrayAsync(token);
            if (contracts.Length == 0) return Missing("No ATM contract");
            var expiry = contracts[0].ExpiryDate!.Value;
            var pair = contracts.Where(x => x.ExpiryDate == expiry).ToArray();
            if (pair.Length != 2 || pair[0].Type == pair[1].Type || pair.Any(x => string.IsNullOrWhiteSpace(x.GrowwSymbol)))
                return Missing("No unique matched ATM pair");
            var call = pair.Single(x => x.Type == InstrumentType.CallOption);
            var put = pair.Single(x => x.Type == InstrumentType.PutOption);
            async Task<GrowwHistoricalCandles> Fetch(string symbol)
            {
                var req = new GrowwHistoricalCandleRequest("NSE", "FNO", symbol, end.AddMinutes(-6), end, "1minute");
                return await (gateway is PaperMarketDataGateway paper
                    ? paper.ReadPremiumHistoryAsync(source, req, token)
                    : gateway.GetHistoricalCandlesAsync(req, token)).WaitAsync(token);
            }
            var legs = await Task.WhenAll(Fetch(call.GrowwSymbol!), Fetch(put.GrowwSymbol!));
            if (Leg(legs[0], source, end) is not { } ce || Leg(legs[1], source, end) is not { } pe ||
                timeProvider.GetUtcNow() >= deadline || token.IsCancellationRequested)
                return Missing("Missing or late matching premiums");
            var prices = new NiftyMomentumPolicy.Pair(ce.Close, pe.Close, ce.Before, pe.Before,
                expiry.DayNumber - tradeDate.DayNumber);
            var signal = NiftyMomentumPolicy.Evaluate(context, bars, basis, bank, sensex, prices,
                positions.Onsets, positions.Pullbacks);
            cycleInputs["niftyMomentum"] = new { route = signal?.StrategyId, strike, expiry, prices, source };
            return signal is null ? null : new(signal, signal.Direction == Direction.Buy ? call.Id : put.Id);
        }
        catch (Exception e) when (!stopping.IsCancellationRequested && e is GrowwApiException or
            HttpRequestException or TimeoutException or OperationCanceledException or InvalidDataException or
            InvalidOperationException or System.Text.Json.JsonException or System.Data.Common.DbException or FormatException)
        { return Missing(e.GetType().Name); }

        MomentumEntry? Missing(string reason)
        {
            cycleInputs["niftyMomentum"] = reason;
            return null;
        }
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
