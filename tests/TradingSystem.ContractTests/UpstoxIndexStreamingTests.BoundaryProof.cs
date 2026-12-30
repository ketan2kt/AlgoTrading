using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Infrastructure.MarketData;
using Proof = TradingSystem.Infrastructure.MarketData.NiftyDecisionFeed.FutureProof;
using TradeStamp = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.TradeStamp;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Fact]
    public void SensexVolumeRecoveryRequiresVerifiedPairAndStillMissingActiveVolume()
    {
        var clock = new Clock { Now = At.AddMilliseconds(550) };
        using var route = new PaperDataSource(null!, clock);
        var feed = new NiftyDecisionFeed(clock, route);
        var id = Guid.NewGuid();
        string? Other() => feed.Standby(true, "Groww", At, id);
        feed.SensexFutureStored("Upstox", id, At);
        Assert.Null(Other());
        feed.ObserveBar(NiftyDecisionFeed.SensexKey, At.AddMinutes(-1), At, 102,105,99,103,0);
        feed.ObserveBar(NiftyDecisionFeed.SensexKey, At.AddMinutes(-1), clock.Now, 102,105,99,103,0);
        Assert.Null(Other());
        route.RecordReady("SENSEX", "Upstox");
        Assert.Null(feed.Standby(true,"Groww",At,Guid.NewGuid()));
        Assert.Null(feed.Standby(false,"Groww",At,id));
        Assert.Equal("Upstox", Other());
        clock.Now = At.AddSeconds(4);
        Assert.Null(Other());
        clock.Now = At.AddMilliseconds(850);
        feed.SensexFutureStored("Groww", id, At);
        Assert.Null(Other());
    }

    [Fact]
    public void AHealthyQuoteCannotUndoACandleHandoffOrCountTheSameMinuteTwice()
    {
        var proof = new NiftyDecisionFeed.ReturnProof();
        Assert.True(proof.CanReturn(At));
        proof.Switched("Upstox",At);
        proof.Timely(At);
        proof.Timely(At.AddMinutes(1));
        proof.Timely(At.AddMinutes(1));
        Assert.False(proof.CanReturn(At.AddSeconds(105)));
        proof.Timely(At.AddMinutes(3));
        Assert.False(proof.CanReturn(At.AddSeconds(195)));
        proof.Timely(At.AddMinutes(4));
        Assert.True(proof.CanReturn(At.AddSeconds(255)));
        Assert.False(proof.CanReturn(At.AddMinutes(5)));
        Assert.True(proof.CanReturn(At.AddDays(1)));
        proof.Switched("Groww",At.AddMinutes(5));
        Assert.True(proof.CanReturn(At.AddMinutes(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyWarmCompleteStandbyCanRecoverAnUndeliveredClose(bool sensex)
    {
        var clock = new Clock { Now = At.AddMilliseconds(210) };
        using var route = new PaperDataSource(null!,clock);
        var feed = new NiftyDecisionFeed(clock,route);
        var (_, contract) = NiftyFixture(clock);
        feed.Track(contract);
        feed.Bind(FutureKey);
        var market = sensex ? "SENSEX" : "NIFTY";
        route.RecordReady(market,"Upstox");
        feed.ObserveSpot(At,clock.Now,104);
        Assert.Null(feed.Standby(sensex,"Groww",At));
        void Close(string key)
        {
            feed.ObserveBar(key,At.AddMinutes(-1),At,102,105,99,103,320);
            feed.ObserveBar(key,At.AddMinutes(-1),clock.Now,102,105,99,103,320);
        }
        Close(sensex ? NiftyDecisionFeed.SensexKey : NiftyDecisionFeed.CashKey);
        if (!sensex)
        {
            Assert.Null(feed.Standby(false,"Groww",At));
            Close(FutureKey);
        }
        Assert.Equal("Upstox",feed.Standby(sensex,"Groww",At));
        clock.Now = At.AddMilliseconds(1350);
        if (!sensex) Assert.Null(feed.Standby(false,"Groww",At));
        feed.ObserveSpot(clock.Now,clock.Now,104);
        Assert.Equal("Upstox",feed.Standby(sensex,"Groww",At));
        if (sensex) feed.SensexStored("Groww",At);
        else feed.Stored("Groww",At);
        Assert.Null(feed.Standby(sensex,"Groww",At));
    }

    [Theory]
    [InlineData("rebind", 1)]
    [InlineData("prior-provider", 1)]
    [InlineData("current-provider", 0)]
    [InlineData("complete", 0)]
    [InlineData("conflict", 0)]
    [InlineData("after-deadline", 0)]
    public async Task NiftyHandoffRechecksMissingFutureWithoutRepeatingOrOverwritingProof(string scenario, int expected)
    {
        var clock = new Clock { Now = At.AddMilliseconds(115) };
        var (feed, _) = NiftyFixture(clock);
        var start = At.AddMinutes(-1);
        feed.ObserveBar(FutureKey,start,At,102,105,99,103,320);
        feed.ObserveBar(FutureKey,start,clock.Now,102,105,99,103,320);
        var reads = 0;
        Task Probe() => feed.RecoverFutureAsync(At, (_,_,_,_) =>
        {
            reads++;
            return Task.FromResult<Proof?>(new(new Premium(102,105,99,103,320,0),null));
        }, default);
        await Probe();
        Assert.Equal(0,reads);
        clock.Now = At.AddMilliseconds(490);
        if (scenario == "conflict") feed.ObserveBar(FutureKey,start,clock.Now,102,105,99,104,320);
        else if (scenario != "complete") feed.BindFuture(FutureKey);
        if (scenario == "prior-provider") feed.Stored("Groww",At);
        if (scenario == "current-provider") feed.Stored("Upstox",At);
        foreach (var ms in new[] { 525,700,1000 })
        {
            clock.Now = At.AddMilliseconds(scenario == "after-deadline" ? 1000 : ms);
            await Probe();
        }
        Assert.Equal(expected, reads);
    }

    [Theory]
    [InlineData("final", true)]
    [InlineData("unrolled", true)]
    [InlineData("rounded", true)]
    [InlineData("late", false)]
    [InlineData("reconnect", false)]
    [InlineData("mismatch", false)]
    [InlineData("newer", false)]
    [InlineData("volume", false)]
    [InlineData("no-volume", false)]
    [InlineData("conflict", false)]
    [InlineData("read-fails", false)]
    [InlineData("missing", false)]
    public async Task NiftyFutureRecoveryRequiresVerifiedSameMinute(string scenario, bool valid)
    {
        var clock = new Clock { Now = At.AddMilliseconds(115) };
        var (feed, future) = NiftyFixture(clock);
        var start = At.AddMinutes(-1);
        var epoch = At.AddMilliseconds(-279);
        feed.Print(FutureKey, epoch, clock.Now, 103, 4000, At.AddMilliseconds(-50));
        feed.ObserveSpot(At, clock.Now, 103);
        feed.ObserveBar(NiftyDecisionFeed.CashKey,start,At,102,105,99,103,0);
        feed.ObserveBar(NiftyDecisionFeed.CashKey,start,clock.Now,102,105,99,103,0);
        var reads = 0;
        await feed.RecoverFutureAsync(At, (contract,key,end,_) =>
        {
            reads++;
            if (scenario == "read-fails") throw new HttpRequestException();
            if (scenario == "reconnect") feed.Bind(FutureKey);
            if (scenario == "late") clock.Now = At.AddSeconds(1);
            if (scenario == "conflict") feed.ObserveBar(FutureKey,start,At,102,105,99,104,320);
            var stamp = new TradeStamp((scenario == "rounded" ? At.AddSeconds(-1) :
                scenario == "newer" ? epoch.AddMilliseconds(-1) : epoch).ToUnixTimeMilliseconds(),
                scenario == "mismatch" ? 102 : 103, scenario == "volume" ? 3980 : 4000);
            return Task.FromResult<Proof?>(scenario == "missing" || key != FutureKey ||
                contract.Id != future.Id || end != At ? null : new(new Premium(102,105,99,103,
                    scenario == "no-volume" ? 0 : 320,0), scenario == "final" ? null : stamp));
        }, default);
        await feed.RecoverFutureAsync(At, (_,_,_,_) => { reads++; return Task.FromResult<Proof?>(null); }, default);
        Assert.Equal(1,reads);
        Assert.Equal(valid,feed.Trace().EndsWith("/native",StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("NIFTY",47)]
    [InlineData("SENSEX",48)]
    public void PrimaryIsPreparedForLastSecondRouteChange(string market, int second)
    {
        var last = At.AddMinutes(-1).AddSeconds(second);
        Assert.False(PaperDataContinuityService.ShouldCheckGroww(false,last.AddSeconds(-15)));
        Assert.True(PaperDataContinuityService.ShouldCheckGroww(true,last.AddSeconds(-15)));
        Assert.True(PaperDataContinuityService.ShouldCheckGroww(false,last));
        var clock = new Clock { Now = last };
        using var route = new PaperDataSource(null!,clock);
        route.RecordReady(market,"Groww");
        clock.Now = At.AddMilliseconds(900);
        Assert.True(route.IsReady(market,"Groww"));
        clock.Now = last.AddSeconds(16);
        Assert.False(route.IsReady(market,"Groww"));
    }

    [Theory]
    [InlineData(82500,"same")]
    [InlineData(-82400,"same")]
    [InlineData(82500,"volume")]
    [InlineData(-82400,"price")]
    [InlineData(82500,"next")]
    [InlineData(-82400,"precise")]
    public void SensexVerifiesExchangeTotalForSecondsPrecision(int strike,string kind)
    {
        var clock = new Clock { Now = At.AddMilliseconds(150) };
        var binding = Strike(strike);
        var source = new RetryStrip
        {
            CanStamp = (_,_) => true,
            Read = (_,_) => new Premium(662,664,652,655.85m,920,0),
            StampEpoch = At.AddMilliseconds(kind == "precise" ? -999 : -1000).ToUnixTimeMilliseconds()
        };
        var feed = new SensexContinuationFeed(clock,source);
        feed.Track([binding]);
        var trade = kind == "next" ? At : At.AddMilliseconds(-321);
        feed.Print(binding.Key,trade,clock.Now,Book(trade,kind == "price" ? 656 : 655.85m) with
            { Source = "Upstox", Volume = kind == "volume" ? 9420 : 9400,
              LastTradeTimeEpochMilliseconds = trade.ToUnixTimeMilliseconds() });
        feed.CheckQuietStrikes(At,default);
        Assert.Equal(kind == "same",feed.Snapshot(At.AddMinutes(-16),16)!.Prices[strike][^1].Valid);
    }
}
