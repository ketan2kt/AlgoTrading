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

    private static StrategyPriceBar[] Path(Direction side, bool surge)
    {
        var bars = Enumerable.Range(0, 61).Select(i =>
        {
            var open = surge ? i < 51 ? 100m : 90m + (i - 51) * 1.2m : 100m;
            var close = i == 60 ? 102.1m : surge && i >= 51 ? open + 1.2m : 100m;
            var high = i == 5 ? 104m : i == 60 ? close : surge && i >= 51 ? close + .1m : 102m;
            var low = surge && i >= 51 ? open - .1m : 98m;
            return side == Direction.Buy
                ? new StrategyPriceBar(Start.AddMinutes(i), open, high, low, close)
                : new StrategyPriceBar(Start.AddMinutes(i), 200m-open, 200m-low, 200m-high, 200m-close);
        }).ToArray();
        return bars;
    }

    [Theory,MemberData(nameof(Cases))]
    public void LocalBreakNeedsProgressOnlyOnNifty(string market, Direction side)
    {
        foreach (var surge in new[] { true, false })
        {
            var bars = Path(side, surge);
            var selected = EntryOpportunityPolicy.Select(market, bars, 60, [Route("break",side)],
                _=>new(true,"Ready",[]));
            Assert.Equal(market != "nifty", selected.Candidate is not null);
            var cleared = side == Direction.Buy ? 106m : 94m;
            bars[^1] = new(bars[^1].OpenTimeUtc, 100m, 106m, 94m, cleared);
            Assert.NotNull(EntryOpportunityPolicy.Select(market, bars, 60, [Route("break",side)],
                _=>new(true,"Ready",[])).Candidate);
        }
    }

    [Theory,MemberData(nameof(Cases))]
    public void BankRangeRequiresBothAnUnresolvedMoveAndExpensiveOptionRisk(string market, Direction side)
    {
        var bars = Bars();
        EntryOpportunity? Select() => EntryOpportunityPolicy.Select(market, bars, 60,
            [Route("entry",side)], _=>new(true,"Ready",[])).Opportunity;
        var frozen = Select();
        var expensive = BankIndexOptionAdmissionPolicy.Evaluate(120m,119m,120m,1,.05m,10m);
        Assert.Equal(market == "bank-nifty", BankIndexOptionAdmissionPolicy.NeedsRangeRecovery(frozen,expensive));
        Assert.False(BankIndexOptionAdmissionPolicy.NeedsRangeRecovery(frozen,
            BankIndexOptionAdmissionPolicy.Evaluate(100m,99m,100m,1,.05m,10m)));
        bars[^1] = new(bars[^1].OpenTimeUtc,100m,103m,97m,side==Direction.Buy?103m:97m);
        Assert.False(BankIndexOptionAdmissionPolicy.NeedsRangeRecovery(Select(),expensive));
        Assert.Equal(market == "bank-nifty", BankIndexOptionAdmissionPolicy.NeedsRangeRecovery(frozen,expensive));
    }

    [Theory,MemberData(nameof(Cases))]
    public void FailedBreakNeedsTwoClosesBeyondTheSameRangeNotJustElapsedTime(string market, Direction side)
    {
        var bars = new List<StrategyPriceBar>();
        void Add(decimal open, decimal high, decimal low, decimal close)
        {
            var time = Start.AddMinutes(bars.Count);
            bars.Add(side == Direction.Buy ? new(time, open, high, low, close)
                : new(time, 200m-open, 200m-low, 200m-high, 200m-close));
        }
        EntryOpportunity? Select(Direction direction) => EntryOpportunityPolicy.Select(market, bars, 60,
            [Route("entry",direction) with { Invalidation = direction == Direction.Buy ? 80m : 120m }],
            _=>new(true,"Ready",[])).Opportunity;
        var expensive = BankIndexOptionAdmissionPolicy.Evaluate(60m,59.95m,60m,1,.05m,10m);
        var cheap = BankIndexOptionAdmissionPolicy.Evaluate(55m,54.95m,55m,1,.05m,10m);
        Assert.True(expensive.Permitted && cheap.Permitted);
        for (var i = 0; i < 30; i++) Add(100m,101m,99m,100m);
        Add(100m,101m,94m,94m);
        Add(94m,102m,93m,102m);
        Add(102m,103m,101m,103m);
        for (var i = 0; i < 65; i++) Add(100m,102m,98m,100m);
        Add(100m,104m,99m,104m);
        foreach (var direction in Sides)
        {
            var setup = Select(direction);
            Assert.NotNull(setup);
            Assert.Equal(market == "bank-nifty", BankIndexOptionAdmissionPolicy.NeedsRangeRecovery(setup,expensive));
            Assert.False(BankIndexOptionAdmissionPolicy.NeedsRangeRecovery(setup,cheap));
        }
        Add(104m,105m,103m,105m);
        Assert.NotNull(Select(side));
        Assert.Null(Select(side)!.UnreclaimedRangeAtr);
        bars.RemoveAt(33);
        bars.RemoveAt(bars.Count - 1);
        Assert.Null(Select(side)!.UnreclaimedRangeAtr);
    }

    [Theory,MemberData(nameof(Cases))]
    public void RejectionMustDominateBothTheBreakAndCandleBody(string market, Direction side)
    {
        var bars = Path(side, true);
        var last = bars[^1];
        var sign = side == Direction.Buy ? 1m : -1m;
        bool Defers(decimal body, decimal wick)
        {
            var open = last.Close - sign * body;
            var tip = last.Close + sign * wick;
            bars[^1] = new(last.OpenTimeUtc, open, Math.Max(open,tip), Math.Min(open,tip), last.Close);
            var selected = EntryOpportunityPolicy.Select(market, bars, 60, [Route("break",side)],
                _=>new(true,"Ready",[]));
            return BankIndexOptionAdmissionPolicy.NeedsRangeRecovery(selected.Opportunity,
                BankIndexOptionAdmissionPolicy.Evaluate(150m,149m,150m,1,.05m,10m));
        }
        Assert.Equal(market == "bank-nifty", Defers(1m, 2m));
        Assert.False(Defers(3m, 2m));
        Assert.False(Defers(1m, .2m));
    }

    [Theory,MemberData(nameof(Cases))]
    public void NeitherMarketInfersProgressAcrossMissingMinutes(string market, Direction side)
    {
        foreach (var bars in new[] { Bars(), Path(side, false), Path(side, true) })
        {
            var selected = EntryOpportunityPolicy.Select(market, bars.Where((_, i)=>i!=bars.Length-3).ToArray(),
                60, [Route("break",side)], _=>new(true,"Ready",[]));
            Assert.NotNull(selected.Opportunity);
            Assert.Null(selected.Opportunity.UnreclaimedRangeAtr);
        }
    }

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
