using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task RestartUsesOnlyCompleteSameProviderCashSessions()
    {
        await using var f = await Fixture.CreateAsync();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var start = IndexEntrySession.Start(new DateOnly(2026, 12, 14));
        var id = Guid.NewGuid();
        db.Instruments.Add(new(id, "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, start));
        Candle Bar(int d, int i, string provider = "Groww") => new(Guid.NewGuid(), id,
            start.AddDays(d).AddMinutes(i), 60, 100, 105, 90, 100, 0, provider);
        for (var d = -7; d <= -3; d++)
            for (var i = 0; i < 375; i++)
                if (d != -4 || i != 374) db.Candles.Add(Bar(d, i));
        db.Candles.Add(Bar(-4, 374, "Upstox"));
        await db.SaveChangesAsync();
        Task<DateTimeOffset> From(string source) =>
            GrowwSensexFuturesMarketDataService.FirstMissingCashAsync(db, id, source, start, default);
        Assert.Equal(start.AddDays(-4), await From("Groww"));
        Assert.Equal(start.AddDays(-7), await From("Upstox"));
        db.Candles.Add(Bar(-4, 374));
        await db.SaveChangesAsync();
        Assert.Equal(start, await From("Groww"));
    }

    private static Instrument NiftyTestOption(DateTimeOffset at, DateOnly expiry, int strike, bool call)
    {
        var symbol = $"NIFTY{strike}{(call ? "CE" : "PE")}";
        var option = new Instrument(Guid.NewGuid(), "NSE", symbol, InstrumentSegment.FuturesAndOptions,
            call ? InstrumentType.CallOption : InstrumentType.PutOption, at);
        option.UpdateBrokerMetadata(symbol, "NSE-" + symbol, expiry, strike, 65, .05m);
        return option;
    }

    private static GrowwHistoricalCandle OptionMinute(DateTimeOffset at, decimal close, long volume, decimal? oi)
        => new(at.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            close, close, close, close, volume, oi);

    private static async Task CheckEntryLots(Fixture f, StrategySignal signal)
    {
        foreach (int lots in new[] { 5, 10 })
        {
            f.Lots.Read = _ => Task.FromResult(new TradingLotConfiguration(lots, 2));
            var selected = await f.Nifty.ReadEntryLotsAsync(signal, default);
            Assert.Equal(lots, selected);
            var risk = OptionRiskBudgetPolicy.Size(150, 135, 65, selected!.Value, "NSE");
            Assert.Equal(65 * lots, risk.Quantity);
        }
        Assert.Empty(f.Journal.Records);
    }

    [DockerFact]
    public async Task NiftyRegularOptionStartsEarlyOnceAndPreservesBothSidesAndSizes()
    {
        var day = new DateOnly(2026, 12, 14);
        var start = IndexEntrySession.Start(day);
        var end = start.AddMinutes(255);
        var requests = new List<string>();
        Task<GrowwHistoricalCandles> Fetch(GrowwHistoricalCandleRequest req, CancellationToken token)
        {
            requests.Add(req.GrowwSymbol);
            Assert.Equal(end, req.EndUtc);
            Assert.Equal(end.AddMinutes(-6), req.StartUtc);
            return Task.FromResult(new GrowwHistoricalCandles(Enumerable.Range(0, 6)
                .Select(i => OptionMinute(end.AddMinutes(i - 6), 100 + i, 100, 1000)).ToArray(), null, 1));
        }

        await using var f = await Fixture.CreateAsync(history: Fetch);
        f.Clock.Now = end;
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var gateway = scope.ServiceProvider.GetRequiredService<IGrowwReadOnlyGateway>();
        foreach (int sign in new[] { 1, -1 })
        {
            var symbol = NiftyTestOption(start, day.AddDays(1), 25000 - sign * 50, sign > 0);
            db.Instruments.AddRange(symbol, NiftyTestOption(start, day.AddDays(1), 25000, sign > 0));
            await db.SaveChangesAsync();
            var bars = Enumerable.Range(0, 255).Select(i =>
            {
                decimal open = 25000 + (i - 255) * sign;
                decimal close = open + sign;
                return new StrategyPriceBar(start.AddMinutes(i), open, Math.Max(open, close) + 1,
                    Math.Min(open, close) - 1, close);
            }).ToArray();
            var signal = new StrategySignal(Guid.NewGuid(), "early-pullback-resumption", "1", Guid.NewGuid(),
                sign > 0 ? Direction.Buy : Direction.Sell, SignalEntryType.Market, 25000, 25000 - sign * 10,
                25000 + sign * 20, 2, .8m, default, [], [], end, end.AddMinutes(1));
            foreach (bool preload in new[] { true, false })
            {
                using var premium = new NiftyEntryPremium("Groww", end, f.Clock, default);
                requests.Clear();
                var read = await f.Nifty.PrepareOptionAsync(db, gateway, premium, signal, null, 25000,
                    day, true, bars, 60, end, preload, default);
                Assert.NotNull(read);
                Assert.Equal(symbol.Id, read.Contract.InstrumentId);
                Assert.Equal(preload, read.Evidence.IsValueCreated);
                Assert.Equal(preload ? 1 : 0, requests.Count);
                var result = await read.Evidence.Value;
                Assert.Equal(5m, result.PremiumRise);
                Assert.Same(result, await read.Evidence.Value);
                Assert.Equal(symbol.GrowwSymbol, Assert.Single(requests));
                await CheckEntryLots(f, signal);
            }
        }
    }

    [DockerFact]
    public async Task NiftyPreloadedForecastUsesExactClosedHistoryAndKeepsSelectionAtBothSizes()
    {
        using var json = JsonDocument.Parse(typeof(FastPositionProtectionTests).Assembly
            .GetManifestResourceStream("NiftyForecast.Fixture")!);
        foreach (int scenario in new[] { 1, 3, 2, 4 })
        {
            var switchFeed = scenario == 4;
            var index = switchFeed ? 3 : scenario;
            var row = json.RootElement[index];
            var start = DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("d").GetInt64());
            decimal[][] Rows(string key) => row.GetProperty(key).Deserialize<decimal[][]>()!;
            StrategyPriceBar[] Bars(string key) => Rows(key).Select((r,i) =>
                new StrategyPriceBar(start.AddMinutes(i), r[0], r[1], r[2], r[3], r[4])).ToArray();
            var nifty = Bars("n");
            var peer = Bars("s");
            var end = start.AddMinutes(nifty.Length);
            var fill = end.AddMinutes(1);
            var expiry = DateOnly.FromDateTime(start.UtcDateTime).AddDays(row.GetProperty("e").GetInt32());
            var strike = row.GetProperty("k").GetInt32();
            var history = Rows("h").Select(x => new NiftyForecastDay(x[0], x[1], x[2], x[3])).ToArray();
            decimal prior = row.GetProperty("prior").GetDecimal();
            var chain = Rows("b").ToDictionary(x => ((int)x[0], x[1] > 0, (int)x[2]),
                x => new NiftyForecastLeg(x[3], (long)x[4], x[5]));
            var expected = NiftyForecastPolicy.Select(new(nifty, peer, history, prior,
                row.GetProperty("e").GetInt32(), strike, chain))!;
            var replies = new Dictionary<string, GrowwHistoricalCandles>();
            int reads = 0, faults = 0, otherLegReads = 0;
            var lateSymbols = new System.Collections.Concurrent.ConcurrentBag<string>();
            var late = false;
            int misses = index == 1 ? 4 : 1;
            Task<GrowwHistoricalCandles> Fetch(GrowwHistoricalCandleRequest req, CancellationToken token)
            {
                Interlocked.Increment(ref reads);
                Assert.Equal(end, req.EndUtc);
                Assert.Equal(end.AddMinutes(-13), req.StartUtc);
                var leg = replies[req.GrowwSymbol];
                if (late) lateSymbols.Add(req.GrowwSymbol);
                if (req.GrowwSymbol.EndsWith("22600PE", StringComparison.Ordinal))
                    Interlocked.Increment(ref otherLegReads);
                if (req.GrowwSymbol.EndsWith("22600CE", StringComparison.Ordinal) && Interlocked.Increment(ref faults) <= misses)
                    leg = leg with { Candles = [] };
                return Task.FromResult(leg);
            }

            await using var f = await Fixture.CreateAsync(history: Fetch);
            f.Clock.Now = end.AddSeconds(10);
            await using var scope = f.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var peerId = Guid.NewGuid();
            var futureId = Guid.NewGuid();
            var id = Guid.NewGuid();
            db.Instruments.Add(new(peerId, "BSE", "SENSEX", InstrumentSegment.Cash, InstrumentType.Index, start));
            var peerFuture = new Instrument(futureId, "BSE", "SENSEX26OCTFUT",
                InstrumentSegment.FuturesAndOptions, InstrumentType.Future, start);
            peerFuture.UpdateBrokerMetadata("9678", "BSE-SENSEX26OCTFUT", expiry, null, 20, .05m);
            db.Instruments.Add(peerFuture);
            db.Candles.Add(new(Guid.NewGuid(), peerId, start.AddDays(-1).AddMinutes(374),
                60, prior, prior, prior, prior, 0, "Groww"));
            Candle Bar(Guid asset, StrategyPriceBar b) => new(Guid.NewGuid(), asset, b.OpenTimeUtc, 60,
                b.Open, b.High, b.Low, b.Close, (long)b.Volume, "Groww");
            if (switchFeed)
            {
                var front = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26OCTFUT",
                    InstrumentSegment.FuturesAndOptions, InstrumentType.Future, start);
                front.UpdateBrokerMetadata("9679", "NSE-NIFTY26OCTFUT", expiry, null, 65, .05m);
                db.Instruments.Add(front);
                db.Instruments.Add(new(id, "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, start));
                db.Candles.AddRange(nifty.SelectMany(b => new[] { Bar(id, b), Bar(front.Id, b) }));
            }
            db.Candles.AddRange(peer.SelectMany(b => new[] { Bar(peerId, b), Bar(futureId, b) }));
            var contracts = new Dictionary<(int, bool), Guid>();
            for (int wing = -2; wing <= 2; wing++)
            foreach (var call in new[] { true, false })
            {
                var option = NiftyTestOption(start, expiry, strike + wing * 50, call);
                db.Instruments.Add(option);
                contracts[(wing, call)] = option.Id;
                var candles = chain.Where(x => x.Key.Item1 == wing && x.Key.Item2 == call)
                    .Select(x => OptionMinute(end.AddMinutes(-1 - x.Key.Item3),
                        x.Value.Close, x.Value.Volume, x.Value.OpenInterest)).ToList();
                // Synthetic outer leg for the OI wiring test, no OI votes.
                // The separate missing-strike case keeps the original gap.
                if (index == 1 && wing == -2)
                    candles.Add(OptionMinute(end.AddMinutes(-1), 101, 25, null));
                replies.Add(option.GrowwSymbol!, new(candles, null, 1));
            }
            await db.SaveChangesAsync();
            var ranges = new PeerTurnSessionRanges.Reference(start, id, peerId, 100, 100);
            var futures = nifty.Select(b => Bar(id, b)).ToArray();
            var seed = new AutomatedPaperTradingService.ForecastSeed("Groww", end, nifty, futures, ranges, history, 0);
            if (switchFeed)
            {
                // The previous decision's price and even its timestamp must
                // not be used to select the new provider's contracts.
                seed = seed with { Source = "Upstox", Bars = [], Futures = [] };
                Assert.Null(f.Nifty.WarmNextForecast(seed, "Groww", default));
                f.Services.GetRequiredService<NiftyDecisionFeed>().For("Groww")
                    .ObserveSpot(f.Clock.Now, f.Clock.Now, nifty[^1].Close);
            }
            var work = f.Nifty.WarmNextForecast(seed, "Groww", default);
            Assert.NotNull(work);
            await work.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(f.Nifty.PreparedForecast("Groww", end));
            Assert.Null(f.Nifty.PreparedForecast("Upstox", end));
            Assert.Null(f.Nifty.PreparedForecast("Groww", end.AddMinutes(1)));
            Assert.True(reads >= 3);
            if (index == 1)
            {
                Assert.Equal(misses, faults);
                Assert.Null(f.Nifty.WarmNextForecast(seed, "Groww", default));
                f.Clock.Now = end.AddSeconds(41);
                var firstPass = reads;
                late = true;
                var retry = f.Nifty.WarmNextForecast(seed, "Groww", default);
                Assert.NotNull(retry);
                await retry.WaitAsync(TimeSpan.FromSeconds(10));
                // The missing ATM close plus the two deliberately OI-poor
                // outer strikes. Never refresh the other seven valid inputs.
                Assert.Equal(firstPass + 3, reads);
                Assert.Equal("22500CE,22500PE,22600CE",
                    string.Join(',',lateSymbols.Select(s => s[^7..]).Order()));
                Assert.Null(f.Nifty.WarmNextForecast(seed, "Groww", default));
            }
            Assert.Equal(misses + 1, faults);
            if (index == 1) Assert.Equal(1, otherLegReads);
            var before = reads;
            f.Clock.Now = fill;
            var ctx = new StrategyEvaluationContext(id, fill, nifty[^1].Close, 23000, 22000, 1,
                MarketRegime.StrongBullishTrend, null, .9m, true, true, null, 0);
            var result = await f.Nifty.ReadForecastAsync(db, f.Services.GetRequiredService<IGrowwReadOnlyGateway>(),
                ctx, [.. nifty, nifty[^1] with { OpenTimeUtc = end }], futures, ranges, history, "Groww", 0,
                fill.AddMilliseconds(700), default);
            if (index == 2)
            {
                Assert.Null(result);
                continue;
            }
            Assert.NotNull(result);
            Assert.Equal(before, reads);
            Assert.Equal(expected.Side, result.Signal.Direction);
            Assert.Equal(expected.Id, result.Signal.StrategyId);
            Assert.Equal(contracts[(0, expected.Side == Direction.Buy)], result.Contract);
            await CheckEntryLots(f, result.Signal);
        }
    }

    [DockerFact]
    public async Task NiftyMomentumPreloadsAndRepairsBothSidesAndRechecksPeerWithoutPlacingOrders()
    {
        var start = IndexEntrySession.Start(new DateOnly(2026, 12, 14));
        var end = start.AddMinutes(105);
        var expiry = new DateOnly(2026,12,18);
        foreach (int sign in new[] { 1, -1 })
        {
            var call = NiftyTestOption(start, expiry, 25000, true);
            var put = NiftyTestOption(start, expiry, 25000, false);
            var missing = sign > 0 ? call : put;
            int attempts = 0, total = 0;
            Task<GrowwHistoricalCandles> Fetch(GrowwHistoricalCandleRequest req, CancellationToken token)
            {
                Interlocked.Increment(ref total);
                Assert.Equal(end, req.EndUtc);
                Assert.Equal(end.AddMinutes(-6), req.StartUtc);
                bool partial = req.GrowwSymbol == missing.GrowwSymbol && Interlocked.Increment(ref attempts) == 1;
                return Task.FromResult(new GrowwHistoricalCandles(Enumerable.Range(0, partial ? 5 : 6)
                    .Select(i => OptionMinute(end.AddMinutes(i - 6), 100 + i, 25, 900)).ToArray(), null, 1));
            }
            await using var f = await Fixture.CreateAsync(history: Fetch);
            f.Clock.Now = end;
            await using var scope = f.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var peer = new Instrument(Guid.NewGuid(), "BSE", "SENSEX", InstrumentSegment.Cash, InstrumentType.Index, start);
            db.Instruments.AddRange(peer, call, put);
            var bars = Enumerable.Range(0, 105).Select(i => i < 100
                ? new StrategyPriceBar(start.AddMinutes(i), 25000,25010,24990,25000)
                : new StrategyPriceBar(start.AddMinutes(i), 25000,25009,24991,25000 - sign)).ToArray();
            var id = Guid.NewGuid();
            var basis = new NiftyMomentumPolicy.Reference(100, 25000, .1m);
            var ranges = new PeerTurnSessionRanges.Reference(start, id, peer.Id, 100, 100);
            var window = new NiftyOptionWindow("Groww", end, 6, f.Clock);
            foreach (var at in new[] { start, end.AddMinutes(-16), end.AddMinutes(-6), end.AddMinutes(-5) })
                db.Candles.Add(new(Guid.NewGuid(), peer.Id, at, 60, 80000, 80002, 79998, 80000, 0, "Groww"));
            await db.SaveChangesAsync();
            var preload = await f.Nifty.LoadMomentumAsync(end, bars, ranges, basis, "Groww", 0, 0, window, default);
            Assert.True(preload.PeerPending);
            Assert.Equal(0, total);
            db.Candles.Add(new(Guid.NewGuid(), peer.Id, end.AddMinutes(-1), 60, 80000, 80002, 79998, 80000 + sign, 0, "Groww"));
            await db.SaveChangesAsync();
            var ctx = new StrategyEvaluationContext(id, end, bars[^1].Close, 25010, 24990, 1,
                MarketRegime.StrongBullishTrend, null, .8m, true, true, null, 0);
            using var premium = new NiftyEntryPremium("Groww", end, f.Clock, default);
            var result = await f.Nifty.ReadMomentumAsync(Task.FromResult(preload), ctx, bars, ranges, basis, "Groww",
                0, 0, window, premium, default, default);
            Assert.NotNull(result);
            Assert.Equal(missing.Id, result.Contract);
            Assert.Equal(sign == 1 ? Direction.Buy : Direction.Sell, result.Signal.Direction);
            Assert.Equal(3, total);
            Assert.Equal(2, attempts);
            await CheckEntryLots(f, result.Signal);
            // Price reads finished before the read deadline; a slower chart
            // may consume them later, but never in the next minute.
            var complete = await f.Nifty.LoadMomentumAsync(end, bars, ranges, basis, "Groww", 0, 0, window, default);
            Assert.NotNull(complete.Pair);
            var expired = new CancellationToken(true);
            Task<AutomatedPaperTradingService.MomentumEntry?> Consume() => f.Nifty.ReadMomentumAsync(
                Task.FromResult(complete), ctx, bars, ranges, basis, "Groww", 0, 0, window, premium, expired, default);
            f.Clock.Now = end.AddMilliseconds(600);
            Assert.Equal(missing.Id, (await Consume())?.Contract);
            f.Clock.Now = end.AddMinutes(1);
            Assert.Null(await Consume());
            Assert.Equal(3, total);
        }
    }
}
