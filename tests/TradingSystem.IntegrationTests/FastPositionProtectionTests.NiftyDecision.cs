using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task NiftyDecisionUsesConfirmedMinutesBeforeBackfillAndOnlyOnce()
    {
        await using var f = await Fixture.CreateAsync();
        var end = f.Clock.Now;
        var open = end.AddMinutes(-1);
        var index = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, end);
        var future = new Instrument(Guid.NewGuid(), "NSE", "NIFTY26DECFUT",
            InstrumentSegment.FuturesAndOptions, InstrumentType.Future, end);
        future.UpdateBrokerMetadata("8321", "NSE-NIFTY26DECFUT", new(2026,12,29), null, 65, .05m);
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        db.Instruments.AddRange(index, future);
        void Add(Instrument asset, DateTimeOffset at) => db.Candles.Add(new(Guid.NewGuid(), asset.Id, at,
            60, 25000, 25005, 24995, 25000, asset == future ? 500 : 0, "Upstox"));
        for (var at = end.AddMinutes(-48); at < open; at = at.AddMinutes(1))
        {
            Add(index, at);
            Add(future, at);
        }
        await db.SaveChangesAsync();
        var source = f.Services.GetRequiredService<PaperDataSource>();
        await source.InitializeAsync(default);
        var feed = f.Services.GetRequiredService<NiftyDecisionFeed>();
        feed.Track(future);
        feed.Bind("NSE_FO|8321");
        var run = typeof(AutomatedPaperTradingService).GetMethod("RunCycleAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task Cycle() => (Task)run.Invoke(f.Nifty, [CancellationToken.None])!;
        await Cycle();
        Assert.False(await db.MarketStrategyAudits.AnyAsync());
        Assert.Equal("Groww", source.Source);
        source.RecordReady("NIFTY", "Upstox");
        foreach (var delay in new[] { 100, 205 })
        {
            f.Clock.Now = end.AddMilliseconds(delay);
            feed.ObserveSpot(f.Clock.Now, f.Clock.Now, 25000);
            feed.ObserveBar(NiftyDecisionFeed.CashKey, open, f.Clock.Now, 25000, 25005, 24995, 25000, 0);
            feed.ObserveBar("NSE_FO|8321", open, f.Clock.Now, 25000, 25005, 24995, 25000, 500);
        }
        Assert.True(await feed.WaitAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        await Cycle();
        Assert.Equal("Upstox", source.Source);
        Assert.Equal("Groww", source.GetSource("SENSEX"));
        var decisions = db.MarketStrategyAudits.Where(x => x.Outcome == "DecisionSnapshot:v2");
        Assert.False(await decisions.AnyAsync());
        Add(index, end.AddDays(-1));
        await db.SaveChangesAsync();
        await Cycle();
        Assert.Equal(end, (await decisions.SingleAsync()).CandleTimeUtc);
        Assert.False(await db.Candles.AnyAsync(x => x.OpenTimeUtc == open));
        Add(index, open);
        Add(future, open);
        await db.SaveChangesAsync();
        f.Clock.Now = end.AddSeconds(4);
        await Cycle();
        Assert.Equal(1, await decisions.CountAsync());
        Assert.False(await db.Signals.AnyAsync());

        // The next cash bar commits first. The one-second latency target must
        // never turn into permission to use the preceding futures volume.
        var next = end.AddMinutes(1);
        Add(index, end);
        await db.SaveChangesAsync();
        f.Clock.Now = next.AddMilliseconds(1350);
        feed.ObserveSpot(f.Clock.Now, f.Clock.Now, 25000);
        await Cycle();
        Assert.Equal(1, await decisions.CountAsync());
        Add(future, end);
        await db.SaveChangesAsync();
        f.Clock.Now = next.AddMilliseconds(1450);
        await Cycle();
        await Cycle();
        Assert.Equal(2, await decisions.CountAsync());
        Assert.Equal(1, await decisions.CountAsync(x => x.CandleTimeUtc == next));
    }
}
