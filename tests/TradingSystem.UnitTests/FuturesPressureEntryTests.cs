using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class FuturesPressureEntryTests
{
    private static readonly DateTimeOffset End = new(2026,12,11,5,45,0,TimeSpan.Zero);
    private static PressureWindow Frame(string market, Direction side) => new PressureWindow("Upstox",
        market.ToUpperInvariant()+"26DECFUT",End,End.AddSeconds(-1),side==Direction.Buy?68:32,
        side==Direction.Buy?35:65,side==Direction.Buy?55:45,50,28,87,1,"High"){Market=market};

    private static StrategyPriceBar[] Bars(Direction side)
    {
        var bars = Enumerable.Range(0,16).Select(i=>new StrategyPriceBar(End.AddMinutes(i-18),
            99.5m+i,101.4m+i,98.6m+i,100m+i)).ToList();
        bars.Add(new(End.AddMinutes(-2),116m,117m,113.8m,114.5m));
        bars.Add(new(End.AddMinutes(-1),114.6m,116m,114m,115.8m));
        return side==Direction.Buy ? bars.ToArray() : bars.Select(b=>b with
            {Open=300m-b.Open,High=300m-b.Low,Low=300m-b.High,Close=300m-b.Close}).ToArray();
    }

    [Theory]
    [InlineData("nifty",Direction.Buy)]
    [InlineData("nifty",Direction.Sell)]
    [InlineData("bank-nifty",Direction.Buy)]
    [InlineData("bank-nifty",Direction.Sell)]
    [InlineData("sensex",Direction.Buy)]
    [InlineData("sensex",Direction.Sell)]
    public void AdvanceRequiresHeldStructureAndQualifiedLocalTurn(string market, Direction side)
    {
        var bars = Bars(side);
        var frame = Frame(market,side);
        EarlyContinuationDecision? Turn(PressureWindow? f) => FuturesPressureEntryPolicy.Turn(market,bars,f);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
        Assert.Equal(side,Turn(frame)?.Direction);
        Assert.Null(Turn(null));
        Assert.Null(Turn(frame with {Provider="Groww"}));
        var verified = frame with { Provider="Groww", SingleLotEvidence=true };
        Assert.Equal(side,Turn(verified)?.Direction);
        var intent = new EntryOpportunity(market,"momentum-breakout",side,EntryOpportunityPlaybook.Continuation,
            End,End.AddMinutes(2),bars[^1].Close,50,250,110,
            NiftySignalRecoveryPolicy.ExitPlan(MarketRegime.StrongBullishTrend),false);
        var pending = intent with { PressureTrigger = verified };
        Assert.True(FuturesPressureEntryPolicy.StillConfirmed(pending,verified,End.AddSeconds(1)));
        Assert.False(FuturesPressureEntryPolicy.StillConfirmed(pending,frame,End.AddSeconds(1)));
        Assert.False(FuturesPressureEntryPolicy.StillConfirmed(pending,null,End.AddSeconds(1)));
        Assert.False(FuturesPressureEntryPolicy.StillConfirmed(pending,verified,End.AddSeconds(13)));
        Assert.Null(Turn(verified with { CoveragePercent=39,Confidence="Medium" }));
        Assert.Null(Turn(verified with { Samples=7,Confidence="Medium" }));
        Assert.Null(Turn(verified with { Confidence="Low" }));
        Assert.Null(Turn(verified with { LastUtc=End.AddSeconds(-9) }));
        Assert.Null(Turn(verified with { Provider="Unknown" }));
        Assert.Null(Turn(frame with {Market="other"}));
        Assert.Null(Turn(frame with {EndUtc=End.AddMinutes(-1)}));
        Assert.Null(Turn(frame with {Samples=2}));
        Assert.Null(Turn(frame with {Flips=4}));
        Assert.Null(Turn(frame with {PreviousBuy=frame.Buy}));
        Assert.Null(Turn(frame with {FifteenMinuteBuy=side==Direction.Buy?20:80}));
        bars[^1] = side==Direction.Buy?bars[^1] with {Low=113}:bars[^1] with {High=187};
        Assert.Null(Turn(frame));
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void BankAndSensexUseTheSameAdmissionAndDoNotReplaceSelectedRoutes(Direction side)
    {
        var bars = Bars(side);
        var bankFrame = Frame("bank-nifty",side);
        var sensexFrame = Frame("sensex",side);
        var ok = new EntryOpportunityReadiness(true,"Ready",[]);
        var denied = new EntryOpportunityReadiness(false,"Rejected",[]);
        var candles = bars.Select(b=>new Candle(Guid.NewGuid(),Guid.Empty,b.OpenTimeUtc,60,
            b.Open,b.High,b.Low,b.Close,0,"Unit",null)).ToArray();
        var bank = BankNiftyEntrySelectionPolicy.Evaluate(candles,out var unclaimed);
        Assert.True(unclaimed);
        Assert.Same(bank,BankNiftyEntrySelectionPolicy.OfferPressure(bank,true,bars,bankFrame,_=>denied));
        var promoted = BankNiftyEntrySelectionPolicy.OfferPressure(bank,true,bars,bankFrame,_=>ok);
        Assert.Equal(side,promoted.Direction);
        Assert.Equal(bankFrame,promoted.Opportunity?.PressureTrigger);
        Assert.Same(promoted,BankNiftyEntrySelectionPolicy.OfferPressure(promoted,true,bars,bankFrame,_=>ok));
        var state = new MarketStateAssessmentV2(IntradayMarketStateV2.Unavailable,null,0,0,0,0,0,0,0,[]);
        var sensex = SensexEntrySelectionPolicy.Evaluate(new(null,.5m,"Index momentum breakout",[]),bars,
            new(SensexSetupPhase.Unavailable,null,0,0,0,[]),null,state,0,0,0,false);
        Assert.True(sensex.Unclaimed);
        Assert.Same(sensex,SensexEntrySelectionPolicy.OfferPressure(sensex,bars,0,state,sensexFrame,_=>denied));
        // The first pullback rejected a new local extreme. Pressure cannot undo this.
        Assert.Same(sensex,SensexEntrySelectionPolicy.OfferPressure(sensex,bars,0,state,sensexFrame,_=>ok));
        bars[^2] = side==Direction.Buy ? bars[^2] with { High=116.2m } : bars[^2] with { Low=183.8m };
        var accepted = SensexEntrySelectionPolicy.OfferPressure(sensex,bars,0,state,sensexFrame,_=>ok);
        Assert.Equal(side,accepted.Candidate.Direction);
        Assert.Equal(sensexFrame,accepted.Opportunity?.PressureTrigger);
        Assert.Same(accepted,SensexEntrySelectionPolicy.OfferPressure(accepted,bars,0,state,sensexFrame,_=>ok));
        Assert.True(FuturesPressureEntryPolicy.StillConfirmed(accepted.Opportunity,sensexFrame,End.AddSeconds(5)));
        Assert.False(FuturesPressureEntryPolicy.StillConfirmed(accepted.Opportunity,null,End.AddSeconds(5)));
        Assert.False(FuturesPressureEntryPolicy.StillConfirmed(accepted.Opportunity,bankFrame,End.AddSeconds(5)));
        Assert.False(FuturesPressureEntryPolicy.StillConfirmed(accepted.Opportunity,sensexFrame,End.AddSeconds(13)));
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void NiftyRespectsRegimeDataAndNormalAdmission(Direction side)
    {
        var bars = Bars(side);
        var frame = Frame("nifty",side);
        var call = side == Direction.Buy;
        // Developing, not an extended one-way run. Leave room back to the high/low.
        decimal[] closes = [109,110,109.5m,110,111,110,111,112,111,112,113,112.5m,113,114,114.5m,115];
        for (var i=0;i<closes.Length;i++)
        {
            var price = closes[i];
            var high = i>=13 ? 117.6m : price + 1.6m;
            bars[i] = call ? new(bars[i].OpenTimeUtc,price-.3m,high,price-1.9m,price) :
                new(bars[i].OpenTimeUtc,300.3m-price,301.9m-price,300-high,300-price);
        }
        bars[^2] = call ? bars[^2] with { High=117.5m } : bars[^2] with { Low=182.5m };
        var ctx = new StrategyEvaluationContext(Guid.NewGuid(),End,bars[^1].Close,
            bars.Take(3).Max(b=>b.High),bars.Take(3).Min(b=>b.Low),1.5m,
            call?MarketRegime.StrongBullishTrend:MarketRegime.StrongBearishTrend,side,.85m,true,true,null,0)
        {
            RecentCandles=bars, Vwap=call?112m:188m, FastEma=call?114m:186m, SlowEma=call?110m:190m,
            AtrPercent=3.6m/bars[^1].Close*100m, MarketStructure=MarketStructureAnalyzer.Analyze(bars)
        };
        var empty = new StrategyEvaluationResult(null,[]);
        var previous = bars.Take(3).Select(b=>b with { OpenTimeUtc=b.OpenTimeUtc.AddDays(-1) }).ToArray();
        Assert.Null(NiftyEntryOpportunityPolicy.OfferPressure(empty,ctx,bars,[],End,frame).Signal);
        StrategyEvaluationResult Offer(StrategyEvaluationContext c) =>
            NiftyEntryOpportunityPolicy.OfferPressure(empty,c,bars,previous,End,frame);
        Assert.Same(empty,Offer(ctx with {DataTradingPermitted=false}));
        Assert.Same(empty,Offer(ctx with {RegimeTradingPermitted=false}));
        Assert.Same(empty,Offer(ctx with {RegimeBias=call?Direction.Sell:Direction.Buy}));
        var result = Offer(ctx);
        Assert.True(result.Signal != null,string.Join(" ",result.FailedConditions));
        Assert.Equal(side,result.Signal?.Direction);
        Assert.Equal(frame,result.Signal?.Opportunity?.PressureTrigger);
    }

    [Theory]
    [InlineData("nifty",Direction.Buy)]
    [InlineData("nifty",Direction.Sell)]
    [InlineData("bank-nifty",Direction.Buy)]
    [InlineData("bank-nifty",Direction.Sell)]
    [InlineData("sensex",Direction.Buy)]
    [InlineData("sensex",Direction.Sell)]
    public void FailedBreakNeedsPressureAndPriceEvidence(string market, Direction side)
    {
        var bars = Bars(side);
        var call = side==Direction.Buy;
        bars[^1] = call ? new(End.AddMinutes(-1),115m,119m,114m,114.5m) :
            new(End.AddMinutes(-1),185m,186m,181m,185.5m);
        var frame = Frame(market,side);
        var plan = NiftySignalRecoveryPolicy.ExitPlan(MarketRegime.StrongBullishTrend);
        var intent = new EntryOpportunity(market,"momentum-breakout",side,EntryOpportunityPlaybook.Continuation,
            End,End.AddMinutes(2),bars[^1].Close,50,250,call?110:190,plan,false);
        Assert.NotNull(FuturesPressureEntryPolicy.DelayReason(intent,bars,frame));
        Assert.NotNull(FuturesPressureEntryPolicy.DelayReason(intent,bars,
            frame with { Provider="Groww", SingleLotEvidence=true }));
        Assert.Null(FuturesPressureEntryPolicy.DelayReason(intent,bars,frame with { Provider="Groww" }));
        Assert.NotNull(FuturesPressureEntryPolicy.DelayReason(intent,bars,Frame(market,call?Direction.Sell:Direction.Buy)));
        Assert.Null(FuturesPressureEntryPolicy.DelayReason(intent,bars,null));
        Assert.Null(FuturesPressureEntryPolicy.DelayReason(intent,bars,frame with { Confidence="Low" }));
        Assert.Null(FuturesPressureEntryPolicy.DelayReason(intent with {Playbook=EntryOpportunityPlaybook.Reversal},bars,frame));
        Assert.True(FuturesPressureEntryPolicy.StillConfirmed(intent,null,End.AddSeconds(30)));
        bars[^1] = call ? new(End.AddMinutes(-1),116m,121m,115m,117.1m) :
            new(End.AddMinutes(-1),184m,185m,179m,182.9m);
        var opposite = Frame(market,call?Direction.Sell:Direction.Buy);
        Assert.NotNull(FuturesPressureEntryPolicy.DelayReason(intent,bars,opposite));
        Assert.Null(FuturesPressureEntryPolicy.DelayReason(intent,bars,frame));
        bars[^1] = bars[^1] with { Close = call ? 118.5m : 181.5m };
        Assert.Null(FuturesPressureEntryPolicy.DelayReason(intent,bars,opposite));
        Assert.Null(FuturesPressureEntryPolicy.DelayReason(intent,bars,frame));
    }
}
