using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task SensexRecoveryCreatesOnlyTheReboundedContractInTheRegularLedger()
    {
        foreach (var (side, includePrevious, replace) in new[]
            { (1, true, false), (-1, true, false), (1, false, false), (-1, true, true) })
        {
            await using var f = await Fixture.CreateAsync();
            await using var scope = f.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var feed = scope.ServiceProvider.GetRequiredService<SensexContinuationFeed>();
            var leaders = scope.ServiceProvider.GetRequiredService<PeerTurnVolumeCache>();
            var day = new DateOnly(2026,12,18);
            var open = IndexEntrySession.Start(day);
            var now = open.AddMinutes(30);
            var cash = new Instrument(Guid.NewGuid(), "BSE", "SENSEX", InstrumentSegment.Cash, InstrumentType.Index, open);
            var peer = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, open);
            db.Instruments.AddRange(cash, peer);
            if (includePrevious)
                db.Candles.Add(new(Guid.NewGuid(), cash.Id, open.AddDays(-1), 60,
                    79200m, 81000m, 78200m, 80000m-side*300, 0, "Groww"));
            var bindings = Enumerable.Range(795,11).Select(k =>
            {
                var type = side == 1 ? InstrumentType.CallOption : InstrumentType.PutOption;
                var symbol = $"SENSEX26DEC{k}00" + (side == 1 ? "CE" : "PE");
                var instrument = new Instrument(Guid.NewGuid(), "BSE", symbol, InstrumentSegment.FuturesAndOptions, type, open);
                instrument.UpdateBrokerMetadata($"{k}", "BSE-" + symbol, day.AddDays(2), k * 100, 20, 5);
                db.Instruments.Add(instrument);
                return new SensexContinuationFeed.Binding($"BSE_FO|{k}", instrument, side * k * 100);
            }).ToArray();
            feed.Track(bindings);
            for (var i = 0; i < 30; i++)
            {
                var stamp = open.AddMinutes(i);
                decimal index = 80000 + side * (25 + (i-29)*5);
                db.Candles.Add(new(Guid.NewGuid(), cash.Id, stamp, 60, index-5*side, index+17, index-17, index, 0, "Groww"));
                db.Candles.Add(new(Guid.NewGuid(), peer.Id, stamp, 60, index/3, index/3+1, index/3-1, index/3, 0, "Groww"));
                f.Clock.Now = stamp.AddMinutes(1);
                foreach (var key in PeerTurnVolumeCache.Keys)
                    Assert.True(leaders.Observe(key, stamp, 1000, f.Clock.Now, index/3));
                foreach (var b in bindings)
                {
                    var c = 1500 + (i-29)*6 + (80000-Math.Abs(b.SignedStrike))*side/2;
                    if (b.SignedStrike == side * 80000 - 400) c -= 10;
                    var volume = b.SignedStrike > side * 80000 ? 150 : 1400;
                    feed.Bar(b.Key, stamp, stamp.AddSeconds(59), new(c-1, c+10, c-10, c, volume, 12000));
                }
            }
            await db.SaveChangesAsync();
            var target = bindings.Single(b => b.SignedStrike == side*80000-300);
            foreach (var (ms, price) in new[] { (100,1650m), (700,1644m), (1200,1647m) })
            {
                var at = f.Clock.Now = now.AddMilliseconds(ms);
                feed.Print(target.Key, at, at, new(price,at.ToUnixTimeMilliseconds(),price-.05m,200,
                    price+.05m,200,30000,12000,null) { Source = "Upstox", ObservedAtUtc = at });
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
            Assert.False(await db.MarketPaperPositions.AnyAsync());
            if (includePrevious)
            {
                Assert.True(await db.MarketStrategyAudits.AnyAsync(a => a.Outcome == "RecoverySignalObserved"));
                decimal index = 80000 + side * 30;
                db.Candles.Add(new(Guid.NewGuid(), cash.Id, now, 60, index-5*side, index+17, index-17, index, 0, "Groww"));
                db.Candles.Add(new(Guid.NewGuid(), peer.Id, now, 60, index/3, index/3+1, index/3-1, index/3, 0, "Groww"));
                await db.SaveChangesAsync();
                f.Clock.Now = now.AddMinutes(1);
                foreach (var key in PeerTurnVolumeCache.Keys)
                    Assert.True(leaders.Observe(key, now, 1000, f.Clock.Now, index/3));
                target = bindings.Single(b => b.SignedStrike == side * 80000 - 200);
                // An ordinary refresh retains the series. Losing just the selected key
                // and restoring it must not allow a stale signal to buy that contract.
                if (replace) feed.Track(bindings.Where(b => b.Key != target.Key));
                feed.Track(bindings.Select(b => b with { }));
                feed.Bar(target.Key, now, now.AddSeconds(59), new(1600,1610,1590,1600,1400,12000));
                foreach (var (ms, price) in new[] { (100,1600m), (700,1594m), (1200,1597m) })
                {
                    var at = f.Clock.Now = now.AddMinutes(1).AddMilliseconds(ms);
                    feed.Print(target.Key, at, at, new(price,at.ToUnixTimeMilliseconds(),price-.05m,200,
                        price+.05m,200,30000,12000,null) { Source = "Upstox", ObservedAtUtc = at });
                }
            }
            for (var i = 0; i < 2; i++)
                await f.Markets.RunMarketAsync(TradingMarketCatalog.Sensex, deadline.Token);
            var positions = await db.MarketPaperPositions.AsNoTracking().ToListAsync();
            var outcomes = await db.MarketStrategyAudits.Select(a => a.Outcome).ToListAsync();
            if (replace)
            {
                Assert.Empty(positions);
                Assert.DoesNotContain("PaperPositionOpened", outcomes);
                continue;
            }
            if (!includePrevious)
            {
                Assert.Empty(positions);
                Assert.Contains("MarketLocationRejected", outcomes);
                continue;
            }
            Assert.True(positions.Count > 0, string.Join(", ", outcomes));
            var p = Assert.Single(positions);
            Assert.Equal(SensexContinuationEngine.Strategy, p.Strategy);
            Assert.Equal(target.Instrument.Id, p.ExecutionInstrumentId);
            Assert.Equal(1597.05m, p.EntryPrice);
            Assert.Contains("TradeResearchLink:v2", outcomes);
            Assert.Contains("PaperPositionOpened", outcomes);
        }
    }
}
