using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.IntegrationTests;
public sealed partial class FastPositionProtectionTests
{
    [Theory]
    [InlineData(5, 16)]
    [InlineData(18, 61)]
    [InlineData(31, 61)]
    [InlineData(57, 61)]
    public void HeroZeroDiscoveryTargetsFreshSlotsOnlyOnExpiry(int finished, int scheduled)
    {
        var close = new DateTimeOffset(2026,12,22,9,0,0,TimeSpan.Zero);
        var at = close.AddSeconds(finished);
        var settings = new HeroZeroOptions();
        Assert.Equal(close.AddSeconds(scheduled), at +
            HeroZeroPaperTradingService.DiscoveryDelay(at, true, settings, 60));
        Assert.Equal(TimeSpan.FromSeconds(30), HeroZeroPaperTradingService.DiscoveryDelay(at, false, settings, 60));
        Assert.Equal(TimeSpan.FromSeconds(30), HeroZeroPaperTradingService.DiscoveryDelay(at, true, settings, 300));
    }

    [DockerFact]
    public async Task HeroZeroRequiresCurrentCompleteEvidenceAndHonorsStopOnBothMarkets()
    {
        foreach (var nifty in new[] { true, false })
        foreach (var stream in new[] { false, true })
            await VerifyHeroZeroAsync(nifty, stream);
    }

    private static async Task VerifyHeroZeroAsync(bool nifty, bool stream)
    {
        await using var f = await Fixture.CreateAsync();
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var close = new DateTimeOffset(2026,12,22,9,0,0,TimeSpan.Zero);
        var now = f.Clock.Now = close.AddSeconds(5);
        var market = nifty ? TradingMarketCatalog.Nifty : TradingMarketCatalog.Sensex;
        decimal spot = nifty ? 25000 : 80000;
        decimal premium = nifty ? 20 : 50;
        var index = new Instrument(Guid.NewGuid(),market.Exchange,market.UnderlyingSymbol,InstrumentSegment.Cash,InstrumentType.Index,now);
        db.Instruments.Add(index);
        foreach(var side in new[]{-1,1}){
            var strike=spot + side*(nifty?50:100);
            var name=market.ExecutionUnderlying+"26DEC"+strike+(side>0?"CE":"PE");
            var option = new Instrument(Guid.NewGuid(),market.Exchange,name,InstrumentSegment.FuturesAndOptions,
              side>0?InstrumentType.CallOption:InstrumentType.PutOption,now);
            option.UpdateBrokerMetadata(side>0?"1":"2",market.Exchange+"-"+name,new(2026,12,22),strike,nifty?65:20,5);
            db.Instruments.Add(option);
        }

        void Bar(int i) => db.Candles.Add(new(Guid.NewGuid(),index.Id,close.AddMinutes(-i),60,
            spot-20,i==1?spot+1:spot-15,spot-25,i==1?spot:spot-19,0,"Groww"));
        for (var i = 15; i > 1; i--) if (i != 4) Bar(i);
        if (!stream) Bar(1);
        await db.SaveChangesAsync();
        var sw = new EfPaperKillSwitchService(db, f.Clock);
        var route = f.Services.GetRequiredService<PaperDataSource>();
        var feed = f.Services.GetRequiredService<NiftyDecisionFeed>().For("Groww");
        var key = nifty ? NiftyDecisionFeed.CashKey : NiftyDecisionFeed.SensexKey;
        void Publish(int ms, int extra = 0) => feed.ObserveBar(key, close.AddMinutes(-1),
            close.AddMilliseconds(ms), spot-20, spot+1+extra, spot-25, spot, 0);
        void Reset()
        {
            if (nifty) feed.ResetCash();
            else feed.ResetSensex();
        }
        var mode = "";
        var reads = 0;
        var gateway = new NoNetwork(async (req, token) =>
        {
            if (++reads == 4)
            {
                if (mode == "kill") await sw.SetAsync(true, "test", "test", token);
                if (mode == "reset") Reset();
                if (mode == "switch") await route.UseBackupAsync(market.Code, token);
                if (mode == "stale") f.Clock.Now = close.AddSeconds(31);
                if (mode == "cutoff") f.Clock.Now = close.AddMinutes(30);
            }
            var stamp = f.Clock.Now.ToUnixTimeMilliseconds();
            return req.TradingSymbol == market.UnderlyingSymbol
                ? new GrowwQuote(spot,stamp,null,null,null,null,null,null,null)
                : new GrowwQuote(premium,stamp,premium-.05m,200,premium,200,30000,12000,1000);
        }, route: route);
        using var wake = new LiveExecutionWakeSignal();
        var state = new HeroZeroMonitorState(f.Clock);
        using var hz = new HeroZeroPaperTradingService(f.Services.GetRequiredService<IServiceScopeFactory>(),gateway,state,
            Options.Create(new HeroZeroOptions()),Options.Create(new MarketDataOptions { CandleIntervalSeconds = 60 }),
            f.Clock,f.Evidence,wake,NullLogger<HeroZeroPaperTradingService>.Instance);
        async Task Rejected(string scenario)
        {
            mode = scenario;
            reads = 0;
            f.Clock.Now = now;
            await hz.ScanAsync(market, default);
            Assert.False(await db.MarketPaperPositions.AnyAsync(), scenario);
            Assert.False(await wake.WaitAsync(TimeSpan.Zero, default), scenario);
            if (scenario is "kill" or "reset" or "stale" or "cutoff") Assert.Equal(6, reads);
        }

        if (stream) { Publish(1500); Publish(1600); }
        await Rejected("gap");
        Assert.Contains("consecutive", state.GetSnapshot(market.Code).Explanation, StringComparison.Ordinal);
        Bar(4);
        await db.SaveChangesAsync();
        await sw.SetAsync(true, "test", "test", default);
        await Rejected("initial");
        Assert.Equal(0, reads);
        Assert.Equal("KillSwitch", state.GetSnapshot(market.Code).Status);
        await sw.SetAsync(false, "test", "test", default);
        await Rejected("kill");
        Assert.Equal("KillSwitch", state.GetSnapshot(market.Code).Status);
        await sw.SetAsync(false, "test", "test", default);
        await Rejected("stale");
        await Rejected("cutoff");
        await Rejected("switch");
        Assert.Equal("Upstox", route.GetSource(market.Code));
        await route.UsePrimaryAsync(market.Code, default);
        if (stream)
        {
            await Rejected("reset");
            await Rejected("missing");
            Publish(1700);
            await Rejected("unconfirmed");
            Publish(1800, 1);
            await Rejected("conflict");
            Reset();
            Publish(1900);
            Publish(2000);
        }

        mode = "normal";
        f.Clock.Now = close.AddSeconds(29);
        await hz.ScanAsync(market, default);
        Assert.Equal("Pair opened", state.GetSnapshot(market.Code).Status);
        Assert.True(await wake.WaitAsync(TimeSpan.Zero, default));
        Assert.Equal(2, await db.MarketPaperPositions.CountAsync());
        Assert.Equal(!stream, await db.Candles.AnyAsync(c => c.OpenTimeUtc == close.AddMinutes(-1)));
        await sw.SetAsync(true, "test", "test", default);
        f.Clock.Now = close.AddMinutes(50);
        await hz.ScanAsync(market, default);
        Assert.Equal(2, await db.MarketPaperPositions.CountAsync(x => x.Status != "Active"));
    }
}
