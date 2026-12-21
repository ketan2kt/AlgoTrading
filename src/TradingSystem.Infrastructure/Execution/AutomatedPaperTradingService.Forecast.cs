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
    private async Task<MomentumEntry?> ReadForecastAsync(TradingDbContext db, IGrowwReadOnlyGateway gateway,
        StrategyEvaluationContext context, StrategyPriceBar[] bars, Candle[] futures,
        PeerTurnSessionRanges.Reference reference, NiftyForecastDay[] history,
        string source, int forecasts, CancellationToken stopping)
    {
        // Evaluation is on the fill minute. Do not use the just-completed waiting
        // minute in the forecast, or the volume of the still-forming fill minute.
        var fill = context.ObservedAtUtc;
        var end = fill.AddMinutes(-1);
        var start = reference.Open;
        if (end < start.AddMinutes(15) || fill >= start.AddMinutes(345) ||
            bars.Length < 16 || bars[^1].OpenTimeUtc != end || bars[^2].OpenTimeUtc != end.AddMinutes(-1) ||
            source is not ("Groww" or "Upstox")) return null;
        var deadline = fill.AddMinutes(1);
        var now = timeProvider.GetUtcNow();
        if (now < fill || now >= deadline) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        budget.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(5500, (deadline - now).TotalMilliseconds)));
        var token = budget.Token;
        try
        {
            var peerSource = paperDataSource?.GetSource("SENSEX") ?? "Groww";
            var date = DateOnly.FromDateTime(start.UtcDateTime);
            var peerFuture = await db.Instruments.AsNoTracking().Where(x =>
                x.Type == InstrumentType.Future && x.IsActive && x.Exchange == "BSE" &&
                x.TradingSymbol.StartsWith("SENSEX") && x.ExpiryDate >= date)
                .OrderBy(x => x.ExpiryDate).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(token);
            var peer = await db.Candles.AsNoTracking().Where(x =>
                    (x.InstrumentId == reference.Sensex || x.InstrumentId == peerFuture) &&
                    x.IntervalSeconds == 60 && x.Source == peerSource && x.OpenTimeUtc >= start && x.OpenTimeUtc < end)
                .OrderBy(x => x.OpenTimeUtc).ToListAsync(token);
            var previous = await db.Candles.AsNoTracking().Where(x =>
                    x.InstrumentId == reference.Sensex && x.IntervalSeconds == 60 &&
                    x.Source == peerSource && x.OpenTimeUtc < start && x.OpenTimeUtc >= start.AddDays(-7))
                .RegularEntryHours().OrderByDescending(x => x.OpenTimeUtc)
                .Select(x => new { x.OpenTimeUtc, x.Close }).FirstOrDefaultAsync(token);
            if (previous is null || previous.OpenTimeUtc.TimeOfDay != start.AddMinutes(374).TimeOfDay)
                return Missing("Previous Sensex close unavailable");
            var volumes = peer.Where(x => x.InstrumentId == peerFuture).ToDictionary(x => x.OpenTimeUtc, x => x.Volume);
            var sensex = peer.Where(x => x.InstrumentId == reference.Sensex).Select(x =>
                new StrategyPriceBar(x.OpenTimeUtc, x.Open, x.High, x.Low, x.Close, volumes.GetValueOrDefault(x.OpenTimeUtc))).ToArray();
            var niftyVolumes = futures.ToDictionary(x => x.OpenTimeUtc, x => x.Volume);
            var nifty = bars[..^1].Select(x => x with { Volume = niftyVolumes.GetValueOrDefault(x.OpenTimeUtc) }).ToArray();
            if (nifty.Length != sensex.Length || nifty.Length < 15 || nifty.Length > 343)
                return Missing("Incomplete synchronized reference");

            var through = date.AddDays(Math.Min(8, options.Value.MaximumOptionDaysToExpiry));
            var strike = NiftyForecastPolicy.Strike(nifty[^1].Close);
            var contracts = await db.Instruments.AsNoTracking().Where(x => x.Exchange == "NSE" &&
                x.IsActive && x.TradingSymbol.StartsWith("NIFTY") && x.Segment == InstrumentSegment.FuturesAndOptions &&
                x.StrikePrice >= strike - 100m && x.StrikePrice <= strike + 100m &&
                x.ExpiryDate > date && x.ExpiryDate <= through &&
                (x.Type == InstrumentType.CallOption || x.Type == InstrumentType.PutOption))
                .OrderBy(x => x.ExpiryDate).Select(x => new { x.Id, x.Type, x.ExpiryDate, x.StrikePrice, x.GrowwSymbol })
                .ToArrayAsync(token);
            if (contracts.Length == 0) return Missing("No eligible Nifty expiry");
            var expiry = contracts[0].ExpiryDate!.Value;
            var chain = new Dictionary<(int, bool, int), NiftyForecastLeg>();
            var input = new NiftyForecastInput(nifty, sensex, history, previous.Close, expiry.DayNumber - date.DayNumber, strike, chain);
            if (NiftyForecastPolicy.RequiresInventory(input) is not { } inventory ||
                (!inventory && forecasts >= 1)) return null;

            async Task<GrowwHistoricalCandles> Fetch(string symbol)
            {
                var req = new GrowwHistoricalCandleRequest("NSE", "FNO", symbol, end.AddMinutes(-13), end, "1minute");
                return await (gateway is PaperMarketDataGateway paper
                    ? paper.ReadPremiumHistoryAsync(source, req, token)
                    : gateway.GetHistoricalCandlesAsync(req, token)).WaitAsync(token);
            }

            Guid ce = default, pe = default;
            foreach (int wing in new[] { 0, -1, 1, -2, 2 })
            {
                if (!inventory && Math.Abs(wing) > 1) break;
                var pair = contracts.Where(x => x.ExpiryDate == expiry && x.StrikePrice == strike + wing * 50m)
                    .OrderByDescending(x => x.Type == InstrumentType.CallOption).ToArray();
                if (pair.Length != 2 || pair[0].Type == pair[1].Type || pair.Any(x => string.IsNullOrWhiteSpace(x.GrowwSymbol)))
                    return Missing("No unique matched contract pair");
                if (wing != 0) await Task.Delay(500, token);
                var legs = await Task.WhenAll(Fetch(pair[0].GrowwSymbol!), Fetch(pair[1].GrowwSymbol!));
                for (int i = 0; i < 2; i++)
                    if (!AddForecastBars(chain, legs[i], source, end, wing, i == 0))
                        return Missing("Inconsistent or missing option history");
                if (wing != 0) continue;
                ce = pair[0].Id;
                pe = pair[1].Id;
                if (inventory && !HasAtmInterest(chain)) break;
            }
            var pick = NiftyForecastPolicy.Select(input);
            if (timeProvider.GetUtcNow() >= deadline || token.IsCancellationRequested ||
                (paperDataSource?.GetSource("SENSEX") ?? "Groww") != peerSource ||
                DataSource != source)
                return Missing("Forecast expired or feed changed");
            cycleInputs["niftyForecast"] = new { pick, source, strike, expiry, through = end.AddMinutes(-1) };
            if (pick is null) return null;
            var delta = (pick.Side == Direction.Buy ? 1 : -1) * context.CurrentPrice * Math.Max(.01m, context.AtrPercent) / 100m;
            var signal = new StrategySignal(Guid.NewGuid(), pick.Id, NiftyForecastPolicy.Version,
                context.InstrumentId, pick.Side, SignalEntryType.Market, context.CurrentPrice, context.CurrentPrice - delta,
                context.CurrentPrice + 2 * delta, 2m, context.RegimeConfidence, context.Regime,
                [$"Nifty {pick.Source} · {strike} · {expiry:yyyy-MM-dd}"],
                ["Premium stop or session cutoff."], fill, deadline);
            return new(signal, pick.Side == Direction.Buy ? ce : pe);
        }
        catch (Exception e) when (!stopping.IsCancellationRequested && e is GrowwApiException or
            HttpRequestException or TimeoutException or OperationCanceledException or InvalidDataException or
            InvalidOperationException or System.Text.Json.JsonException or System.Data.Common.DbException or FormatException)
        { return Missing(e.GetType().Name); }

        MomentumEntry? Missing(string reason)
        {
            cycleInputs["niftyForecast"] = reason;
            return null;
        }
    }

    private static bool HasAtmInterest(Dictionary<(int, bool, int), NiftyForecastLeg> chain)
    {
        bool Both(int i) => chain.GetValueOrDefault((0, true, i))?.OpenInterest > 0 &&
                            chain.GetValueOrDefault((0, false, i))?.OpenInterest > 0;
        return Both(3) && Both(9);
    }

    internal static bool AddForecastBars(Dictionary<(int, bool, int), NiftyForecastLeg> chain,
        GrowwHistoricalCandles leg, string source, DateTimeOffset end, int wing, bool call)
    {
        if (leg.Source != source || leg.IntervalInMinutes != 1) return false;
        foreach (var b in leg.Candles)
        {
            var at = GrowwHistoricalCandleImporter.ParseIndiaTimestamp(b.SourceTimestamp);
            if (at >= end || at < end.AddMinutes(-13)) continue;
            if (at.Ticks % TimeSpan.TicksPerMinute != 0 || b.Volume < 0 ||
                b.Low <= 0 || b.Low > Math.Min(b.Open, b.Close) || b.High < Math.Max(b.Open, b.Close)) return false;
            if (!chain.TryAdd((wing, call, (int)(end - at).TotalMinutes - 1), new(b.Close, b.Volume, b.OpenInterest))) return false;
        }
        return chain.GetValueOrDefault((wing, call, 0)) is { Volume: > 0 };
    }
}
