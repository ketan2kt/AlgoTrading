using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class NiftyPeerTurnEntryPolicyTests
{
    private static readonly DateTimeOffset Open=IndexEntrySession.Start(new DateOnly(2026,12,10));
    private static StrategyPriceBar[] Bars(params decimal[] closes) => closes.Select((c,i)=>
        new StrategyPriceBar(Open.AddMinutes(i),i==0?100:closes[i-1],200,1,c)).ToArray();
    private static NiftyPeerTurnEntryPolicy.Turn? Find(StrategyPriceBar[] bars) =>
        NiftyPeerTurnEntryPolicy.Latest(bars,Open,Open.AddMinutes(bars.Length),100);
    private static StrategyEvaluationContext Context(decimal price)=>new(Guid.NewGuid(),Open.AddMinutes(3),
        price,110,90,1,MarketRegime.StrongBullishTrend,Direction.Buy,.78m,true,true,null,0);

    [Theory]
    [InlineData(1,Direction.Buy)]
    [InlineData(-1,Direction.Sell)]
    public void FirstCrossOnlyAndSignedSynchronousPeers(int s,Direction expected)
    {
        var bars=Bars(100+s,100+4*s,100+9*s);
        var turn=Assert.IsType<NiftyPeerTurnEntryPolicy.Turn>(Find(bars));
        Assert.Equal(expected,turn.Direction);Assert.Equal(0,turn.PivotMinute);
        var ctx=Context(100+9*s);
        var signal=Assert.IsType<StrategySignal>(NiftyPeerTurnEntryPolicy.Confirm(ctx,turn,1000,1000+10*s,100,2000,2000+20*s,200));
        Assert.Equal(expected,signal.Direction);Assert.Equal(100,signal.ProposedStopLoss);Assert.Equal(100+35*s,signal.ProposedTarget);
        Assert.Null(Find([..bars,new(Open.AddMinutes(3),100+9*s,200,1,100+11*s)]));
        Assert.Null(NiftyPeerTurnEntryPolicy.Confirm(ctx,turn,1000,1000+10*s,100,2000,2000-20*s,200));
        Assert.Null(NiftyPeerTurnEntryPolicy.Confirm(ctx,turn,1000,1000+10*s,100,0,2000+20*s,200));
    }
    [Fact]
    public void ReversalUsesLastExtremeBeforeFirstCrossNotLaterOrPreviousExtreme()
    {
        var turn=Assert.IsType<NiftyPeerTurnEntryPolicy.Turn>(Find(Bars(109,112,112,109,103)));
        Assert.Equal(Direction.Sell,turn.Direction);Assert.Equal(2,turn.PivotMinute);Assert.Equal(112,turn.Pivot);
    }
    [Fact]
    public void NoCatchupOnMissingBarOrLateSlowOrOvershotCross()
    {
        Assert.Null(Find(Bars(103,105,106,108)));
        Assert.Null(Find(Bars(103,116)));
        var gap=Bars(103,106,109);gap[1]=gap[1] with {OpenTimeUtc=gap[1].OpenTimeUtc.AddMinutes(1)};
        Assert.Null(Find(gap));
        Assert.Null(NiftyPeerTurnEntryPolicy.Latest(Bars(109),Open,Open.AddMinutes(2),100));
        Assert.Null(NiftyPeerTurnEntryPolicy.Latest(Bars(109),Open,Open.AddMinutes(1),0));
    }
    [Fact]
    public void MissingPermissionOrSpentBudgetCannotProduceSignal()
    {
        var turn=Assert.IsType<NiftyPeerTurnEntryPolicy.Turn>(Find(Bars(109)));
        var ctx=Context(109);
        foreach(var blocked in new[]{ctx with {DataTradingPermitted=false},ctx with {RegimeTradingPermitted=false},
            ctx with {CandleIntervalSeconds=300},ctx with {CurrentPrice=105},ctx with {
                TradesByStrategyToday=new Dictionary<string,int>{{NiftyPeerTurnEntryPolicy.Id,3}}}})
            Assert.Null(NiftyPeerTurnEntryPolicy.Confirm(blocked,turn,100,111,100,200,222,200));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void BankRepeatedTurnUsesIdleSlotAndNativeReadinessOnly(int sign)
    {
        var bars=Bars(100+9*sign,100,100+9*sign,100);
        var turn=Assert.IsType<NiftyPeerTurnEntryPolicy.Turn>(NiftyPeerTurnEntryPolicy.Latest(bars,Open,Open.AddMinutes(4),100,true));
        var idle=new IndexMomentumDecision(null,0,[]);
        IndexMomentumDecision Offer(IndexMomentumDecision existing,bool unclaimed,int fills,decimal peer,bool ready)=>
            BankNiftyEntrySelectionPolicy.OfferRepeatedTurn(existing,unclaimed,turn,peer,fills,bars,_=>new(ready,"Gate",[]));
        var active=idle with {Direction=Direction.Buy};
        Assert.Same(active,Offer(active,true,0,.11m,true));
        Assert.Same(idle,Offer(idle,false,0,.11m,true));
        Assert.Same(idle,Offer(idle,true,3,.11m,true));
        Assert.Same(idle,Offer(idle,true,2,.09m,true));
        Assert.Null(Offer(idle,true,2,.11m,false).Direction);
        var admitted=Offer(idle,true,2,.11m,true);
        Assert.Equal(BankNiftyEntrySelectionPolicy.RepeatedPeerTurn,admitted.EntryRoute);
        Assert.Equal(turn.Direction,admitted.Direction);
        Assert.Equal(turn.Pivot,admitted.Opportunity!.Invalidation);
        Assert.True(admitted.Opportunity.ExpiresAtUtc<admitted.Opportunity.PatternAtUtc.AddMinutes(1));
    }

    [Fact]
    public void BankRepeatedTurnRequiresTheStudiedStrikeAndExpiry()
    {
        var day=new DateOnly(2026,11,23);
        Assert.True(BankNiftyEntrySelectionPolicy.MatchesResearchContract(day,day.AddDays(35),63600,63550));
        Assert.False(BankNiftyEntrySelectionPolicy.MatchesResearchContract(day,day.AddDays(36),63600,63550));
        Assert.False(BankNiftyEntrySelectionPolicy.MatchesResearchContract(day,day,63600,63550));
        Assert.False(BankNiftyEntrySelectionPolicy.MatchesResearchContract(day,day.AddDays(10),63500,63550));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void SensexCountsThreePriorConfirmedTurnsAndDoesNotDisplaceAnIncumbent(int sign)
    {
        var bars=Bars(100+9*sign,100,100+9*sign,100);
        var turn=Assert.IsType<NiftyPeerTurnEntryPolicy.Turn>(
            NiftyPeerTurnEntryPolicy.Latest(bars,Open,Open.AddMinutes(4),100,true));
        Assert.Null(NiftyPeerTurnEntryPolicy.Latest(bars[..3],Open,Open.AddMinutes(3),100,true));
        var incumbent=new SensexEntrySelection(new(null,0,"NoSignal",[]),false,false,null,null);
        var idle=incumbent with {Unclaimed=true};
        EntryOpportunityReadiness Ready(SensexEntrySelection s)=>new(true,"Ready",[]);
        Assert.Same(incumbent,SensexEntrySelectionPolicy.OfferRepeatedTurn(incumbent,turn,.12m,0,.7m,bars,Ready));
        Assert.Same(idle,SensexEntrySelectionPolicy.OfferRepeatedTurn(idle,turn,.12m,3,.7m,bars,Ready));
        var accepted=SensexEntrySelectionPolicy.OfferRepeatedTurn(idle,turn,.12m,2,.7m,bars,Ready);
        Assert.Equal(SensexEntrySelectionPolicy.RepeatedTurn,accepted.Candidate.Strategy);
        Assert.Equal(turn.Pivot,accepted.Opportunity!.Invalidation);
        Assert.Null(SensexEntrySelectionPolicy.OfferRepeatedTurn(idle,turn,.12m,0,.7m,bars,_=>new(false,"Denied",[])).Opportunity);
    }
}
