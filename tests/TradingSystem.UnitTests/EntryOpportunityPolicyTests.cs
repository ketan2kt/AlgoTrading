using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class EntryOpportunityPolicyTests
{
    private static readonly string[] Markets=["nifty","sensex","bank-nifty"];
    private static readonly Direction[] Sides=[Direction.Buy,Direction.Sell];
    public static IEnumerable<object[]> Cases()=>Markets.SelectMany(m=>Sides.Select(s=>new object[]{m,s}));
    private sealed record Candidate(string Name);
    private static readonly DateTimeOffset Start=new(2026,12,7,3,45,0,TimeSpan.Zero);
    private static StrategyPriceBar[] Bars()=>Enumerable.Range(0,20).Select(i=>
        new StrategyPriceBar(Start.AddMinutes(i),100m,102m,98m,100m)).ToArray();
    private static EntryOpportunityRoute<Candidate> Route(string name,Direction side,EntryOpportunityPlaybook playbook=EntryOpportunityPlaybook.Continuation)=>
        new(new(name),side,name,playbook,side==Direction.Buy?98m:102m,
            ProfessionalExitPolicy.For(ProfessionalTradeRegime.Transition),true);

    [Theory,MemberData(nameof(Cases))]
    public void FullyQualifiedPrimaryIsPreservedRatherThanReplacedByAnotherRoute(string market,Direction side)
    {
        var selected=EntryOpportunityPolicy.Select(market,Bars(),60,[Route("primary",side),Route("early",side)],
            _=>new(true,"Ready",[]));
        Assert.Equal("primary",selected.Candidate!.Name);
        Assert.Equal(Start.AddMinutes(20),selected.Opportunity!.PatternAtUtc);
        Assert.Equal(100m,selected.Opportunity.Trigger);
    }

    [Theory,MemberData(nameof(Cases))]
    public void BlockedPreliminaryCandidateCannotHideAnIndependentlyReadyEarlyPattern(string market,Direction side)
    {
        var selected=EntryOpportunityPolicy.Select(market,Bars(),60,[Route("primary",side),Route("early",side)],
            c=>new(c.Name=="early",c.Name=="early"?"Ready":"SetupLifecycle",[]));
        Assert.Equal("early",selected.Candidate!.Name);
        Assert.Contains(selected.Reasons,x=>x.Contains("SetupLifecycle",StringComparison.Ordinal));
        var none=EntryOpportunityPolicy.Select(market,Bars(),60,[Route("primary",side),Route("early",side)],
            _=>new(false,"OwnPatternRejected",[]));
        Assert.Null(none.Candidate);
    }

    [Theory,MemberData(nameof(Cases))]
    public void TheSameAttemptCannotRebaseItsZoneOrExecuteAfterItsPatternExpires(string market,Direction side)
    {
        var intent=EntryOpportunityPolicy.Select(market,Bars(),60,[Route("entry",side)],_=>new(true,"Ready",[])).Opportunity!;
        Assert.True(EntryOpportunityPolicy.AllowsExecution(intent,intent.PatternAtUtc.AddSeconds(1),100m,Bars()));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(intent,intent.PatternAtUtc.AddTicks(-1),100m,Bars()));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(intent,intent.ExpiresAtUtc.AddTicks(1),100m,Bars()));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(intent,intent.PatternAtUtc.AddSeconds(1),
            side==Direction.Buy?intent.MaximumEntry+.01m:intent.MinimumEntry-.01m,Bars()));
        Assert.False(EntryOpportunityPolicy.AllowsExecution(intent,intent.PatternAtUtc.AddSeconds(1),intent.Invalidation,Bars()));
    }

    [Theory,MemberData(nameof(Cases))]
    public void AClosedStructuralInvalidationExpiresThePatternEvenIfPriceReturns(string market,Direction side)
    {
        var original=Bars();
        var intent=EntryOpportunityPolicy.Select(market,original,60,[Route("entry",side)],_=>new(true,"Ready",[])).Opportunity!;
        var close=side==Direction.Buy?97m:103m;
        StrategyPriceBar[] broken=[..original,new(Start.AddMinutes(20),100m,104m,96m,close)];
        Assert.False(EntryOpportunityPolicy.AllowsExecution(intent,intent.PatternAtUtc.AddMinutes(1),100m,broken));
    }

    [Theory,MemberData(nameof(Cases))]
    public void ExplicitPlaybooksKeepTheExistingManagementAndTargetExtensionRecipe(string market,Direction side)
    {
        foreach(var playbook in Enum.GetValues<EntryOpportunityPlaybook>())
        {
            var route=Route("typed-pattern",side,playbook);
            var selected=EntryOpportunityPolicy.Select(market,Bars(),60,[route],_=>new(true,"Ready",[]));
            Assert.Equal(playbook,selected.Opportunity!.Playbook);
            Assert.Equal(route.Management,selected.Opportunity.Management);
            Assert.Equal(route.TargetExtension,selected.Opportunity.TargetExtension);
        }
    }

    [Theory,MemberData(nameof(Cases))]
    public void AnUnneededEmptyRefreshUsesTheSameOriginalNativeEntryBars(string market,Direction side)
    {
        var bars=Bars();
        var intent=EntryOpportunityPolicy.Select(market,bars,60,[Route("entry",side)],_=>new(true,"Ready",[])).Opportunity!;
        var index=market=="bank-nifty"?"BANKNIFTY":market.ToUpperInvariant();
        var at=intent.PatternAtUtc.AddSeconds(15);
        var clock=new HistoricalObservedEvaluationClock(index,"regular",at,Guid.NewGuid())
            {EntryRevalidation=new(at,60,[],false)};
        var frame=new HistoricalReplayFrame(at,bars.Select(b=>new HistoricalReplayBar(b.OpenTimeUtc,60,
            b.Open,b.High,b.Low,b.Close){Symbol=index}).ToArray(),new Dictionary<string,HistoricalReplayQuote>())
            {ObservedEvaluation=new([clock])};
        Assert.True(EntryOpportunityPolicy.AllowsReplayExecution(intent,frame,index));
        Assert.False(EntryOpportunityPolicy.AllowsReplayExecution(intent,frame with {CompletedBars=[]},index));
        Assert.False(EntryOpportunityPolicy.AllowsReplayExecution(intent,frame with
            {ObservedEvaluation=new([clock with {EntryRevalidation=new(at,60,[],true)}])},index));
    }

    [Fact]
    public void MalformedOrReorderedInputsCannotInventAnOpportunity()
    {
        var bars=Bars();bars[5]=bars[4];
        Assert.Null(EntryOpportunityPolicy.Select("nifty",bars,60,[Route("entry",Direction.Buy)],_=>new(true,"Ready",[])).Candidate);
        Assert.Equal(EntryOpportunityPlaybook.Reversal,EntryOpportunityPolicy.Playbook("vwap-rejection-reversal"));
        Assert.Equal(EntryOpportunityPlaybook.RangeEscape,EntryOpportunityPolicy.Playbook("range-breakout-retest"));
        Assert.Equal(EntryOpportunityPlaybook.RangeRejection,EntryOpportunityPolicy.Playbook("Sensex range-edge rejection"));
    }
}
