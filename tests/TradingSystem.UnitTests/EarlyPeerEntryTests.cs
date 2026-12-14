using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class EarlyPeerEntryTests
{
    private static readonly DateTimeOffset Start = IndexEntrySession.Start(new(2026,12,14));
    private static readonly DateTimeOffset End = Start.AddHours(1);

    private static StrategyPriceBar[] Chart(bool mirror = false, decimal last = 182m)
    {
        // Fall, a lower wick, one weak green bar, and a red rollover.
        return Enumerable.Range(0,60).Select(i =>
        {
            var price = i switch { 57 => 182m, 58 => 183m, 59 => last, _ => 218m - i/2m };
            var low = i == 57 ? 177m : price - 1m;
            return mirror
                ? new StrategyPriceBar(Start.AddMinutes(i),400-price,400-low,399-price,400-price)
                : new StrategyPriceBar(Start.AddMinutes(i),price,price+1,low,price);
        }).ToArray();
    }
    private static EntryOpportunityReadiness Ready<T>(T _) => new(true,"Ready",[]);

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void CountermoveMustFailAcrossPeersAndFollowPositiveNet(Direction side)
    {
        var bars = Chart(side == Direction.Buy,181.5m);
        var state = EarlyPeerEntryPolicy.PriceState(bars) with
            { State = IntradayMarketStateV2.Transition, Bias = side };
        Assert.Null(EarlyPeerEntryPolicy.SensexSide(Chart(side == Direction.Buy),End,state));
        Assert.Equal(side,EarlyPeerEntryPolicy.SensexSide(bars,End,state));
        Assert.Null(EarlyPeerEntryPolicy.SensexSide(bars,End,state with { State = IntradayMarketStateV2.NoisyChop }));
        Assert.True(EarlyPeerEntryPolicy.SensexPeers(bars,bars,bars,End,side));
        Assert.False(EarlyPeerEntryPolicy.SensexPeers(bars,Chart(side != Direction.Buy),bars,End,side));
        Assert.False(EarlyPeerEntryPolicy.SensexPeers(bars,bars[..^1],bars,End,side));
        var empty = new SensexEntrySelection(new(null,0,"idle",[]),false,false,null,null) { Unclaimed=true };
        SensexEntrySelection Offer(decimal? net) => EarlyPeerEntryPolicy.OfferSensex(empty,bars,side,net,Ready);
        Assert.Same(empty,Offer(null));
        Assert.Same(empty,Offer(0));
        Assert.Same(empty,Offer(-1));
        var selected = Offer(.01m);
        Assert.Equal(side,selected.Candidate.Direction);
        Assert.Equal("Sensex controlled early pullback",selected.Candidate.Strategy);
        Assert.True(selected.Supplemental);
        Assert.False(selected.Unclaimed);
        Assert.Equal(End.AddMinutes(1).AddTicks(-1),selected.Opportunity!.ExpiresAtUtc);
        Assert.Equal(MarketOptionPositionPolicy.ExitPlan("sensex",selected.Candidate.Strategy),selected.Opportunity.Management);
        Assert.Same(selected,EarlyPeerEntryPolicy.OfferSensex(selected,bars,side,100,Ready));
    }

    [Fact]
    public void BankDivergenceRequiresFreshBreadthAndNoExistingSignal()
    {
        var bars = Chart();
        var peers = Chart(true);
        Assert.True(EarlyPeerEntryPolicy.BankSetup(bars,End));
        Assert.False(EarlyPeerEntryPolicy.BankSetup(peers,End));
        Assert.True(EarlyPeerEntryPolicy.BankPeers(peers,peers,End,3));
        Assert.False(EarlyPeerEntryPolicy.BankPeers(peers,peers,End,null));
        Assert.False(EarlyPeerEntryPolicy.BankPeers(peers,peers,End,2));
        Assert.False(EarlyPeerEntryPolicy.BankPeers(peers,bars,End,5));
        var idle = new IndexMomentumDecision(null,0,[]);
        var call = new IndexMomentumDecision(Direction.Buy,.7m,[]);
        Assert.Same(call,EarlyPeerEntryPolicy.OfferBank(call,true,bars,4,Ready));
        Assert.Same(idle,EarlyPeerEntryPolicy.OfferBank(idle,false,bars,4,Ready));
        Assert.Same(idle,EarlyPeerEntryPolicy.OfferBank(idle,true,bars,4,_=>new(false,"blocked",[])));
        var candidate = EarlyPeerEntryPolicy.OfferBank(idle,true,bars,4,Ready);
        Assert.Equal(Direction.Sell,candidate.Direction);
        Assert.Equal(EarlyPeerEntryPolicy.BankRoute,candidate.EntryRoute);
        Assert.Equal(MarketOptionPositionPolicy.ExitPlan("bank-nifty",BankNiftyFailedSetupCooldownPolicy.Strategy),
            candidate.Opportunity!.Management);
        peers[15] = peers[14];
        Assert.False(EarlyPeerEntryPolicy.BankPeers(peers,peers,End,5));
    }
}
