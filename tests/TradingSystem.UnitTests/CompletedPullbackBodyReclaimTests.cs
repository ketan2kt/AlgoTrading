using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class CompletedPullbackBodyReclaimTests
{
    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void ReclaimsBodyBeforeWickWithoutChangingTheNiftyRoute(Direction side)
    {
        var bars = Bars(side);
        Assert.Null(EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateNifty(bars).Direction);
        var result = EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars);
        Assert.Equal(side,result.Direction);
        Assert.True(side==Direction.Buy ? result.Stop<bars[^1].Close : result.Stop>bars[^1].Close);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void DoesNotAnticipateReclaimBeforeTheBodyClosesBeyondThePullbackOpen(Direction side)
    {
        var bars = Bars(side);
        bars[^1] = bars[^1] with { Close=bars[^2].Open };
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars).Direction);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void DoesNotBuyAReclaimThatLosesThePullbackExtreme(Direction side)
    {
        var bars = Bars(side);
        bars[^1] = side==Direction.Buy ? bars[^1] with {Low=bars[^2].Low-.01m}
            : bars[^1] with {High=bars[^2].High+.01m};
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars).Direction);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void KeepsVwapAndContinuousHistoryRequirements(Direction side)
    {
        var bars = Bars(side);
        var vwap = bars[^1].Close+(side==Direction.Buy ? .01m : -.01m);
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars,vwap).Direction);
        bars[^1] = bars[^1] with {OpenTimeUtc=bars[^1].OpenTimeUtc.AddMinutes(1)};
        Assert.Null(EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars).Direction);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void BankSelectionActuallyUsesTheEarlierCompletedBodyRoute(Direction side)
    {
        var bars = Bars(side);
        var candles = bars.Select(b=>new Candle(Guid.NewGuid(),Guid.Empty,b.OpenTimeUtc,60,
            b.Open,b.High,b.Low,b.Close,0,"Unit",null)).ToArray();
        var selected = BankNiftyEntrySelectionPolicy.Evaluate(candles);
        Assert.Equal(side,selected.Direction);
        Assert.Equal(EarlyContinuationEntryPolicy.Strategy,selected.EntryRoute);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void SensexSelectionUsesEarlierBodyInsideItsExistingBudget(Direction side)
    {
        var selected = Sensex(SensexBars(side,1.4m));
        Assert.Equal(side,selected.Candidate.Direction);
        Assert.Equal("Sensex early pullback resumption",selected.Candidate.Strategy);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void SensexEarlierBodyDoesNotBypassTheExistingEma9Budget(Direction side)
    {
        var bars = SensexBars(side,.6m);
        Assert.Equal(side,EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars).Direction);
        Assert.True(PersistentDirectionalThesisAnalyzerV1.EntryExtensionAtr(bars)>1.5m);
        Assert.Null(Sensex(bars).Candidate.Direction);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void BodyOnlyReclaimDoesNotReplaceWickConfirmationInSensexChop(Direction side)
    {
        var bars = SensexBars(Direction.Buy,1.4m);
        for(var i=0;i<11;i++)
        {
            var close = i%2==0 ? 106m : 116m;
            bars[i]=bars[i] with {Open=close-.5m,High=close+1.4m,Low=close-1.4m,Close=close};
        }
        if(side==Direction.Sell) bars=bars.Select(b=>b with
            {Open=300m-b.Open,High=300m-b.Low,Low=300m-b.High,Close=300m-b.Close}).ToArray();
        Assert.Equal(side,EarlyContinuationEntryPolicy.EvaluateBodyReclaim(bars).Direction);
        Assert.Null(Sensex(bars).Candidate.Direction);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public void NewBodyRouteDoesNotCreateAnAdditionalActiveSensexPosition(Direction side)
    {
        var bars = SensexBars(side,1.4m);
        var selected=SensexEntrySelectionPolicy.Evaluate(new(null,.5m,"Index momentum breakout",[]),bars,
            new(SensexSetupPhase.Unavailable,null,0,0,0,[]),null,
            new(IntradayMarketStateV2.Unavailable,null,0,0,0,0,0,0,0,[]),0,0,0,true);
        Assert.Null(selected.Candidate.Direction);
    }

    private static SensexEntrySelection Sensex(StrategyPriceBar[] bars) => SensexEntrySelectionPolicy.Evaluate(
        new(null,.5m,"Index momentum breakout",[]),bars,
        new(SensexSetupPhase.Unavailable,null,0,0,0,[]),null,
        new(IntradayMarketStateV2.Unavailable,null,0,0,0,0,0,0,0,[]),0,0,0,false);

    private static StrategyPriceBar[] SensexBars(Direction side,decimal wick)
    {
        var bars = Enumerable.Range(0,16).Select(i=>new StrategyPriceBar(DateTimeOffset.UnixEpoch.AddMinutes(i),
            99.5m+i,100m+i+wick,100m+i-wick,100m+i)).ToList();
        bars.Add(new(DateTimeOffset.UnixEpoch.AddMinutes(16),116m,117m,113.8m,114.5m));
        bars.Add(new(DateTimeOffset.UnixEpoch.AddMinutes(17),114.6m,116.5m,114m,116.2m));
        return side==Direction.Buy ? bars.ToArray() : bars.Select(b=>b with
            {Open=300m-b.Open,High=300m-b.Low,Low=300m-b.High,Close=300m-b.Close}).ToArray();
    }

    private static StrategyPriceBar[] Bars(Direction side)
    {
        var bars = Enumerable.Range(0,10).Select(i=>new StrategyPriceBar(DateTimeOffset.UnixEpoch.AddMinutes(i),
            99.5m+i,100.6m+i,99.4m+i,100m+i)).ToList();
        bars.Add(new(DateTimeOffset.UnixEpoch.AddMinutes(10),110m,111m,107.8m,108.5m));
        bars.Add(new(DateTimeOffset.UnixEpoch.AddMinutes(11),108.6m,110.5m,108m,110.2m));
        return side==Direction.Buy ? bars.ToArray() : bars.Select(b=>b with
            {Open=200m-b.Open,High=200m-b.Low,Low=200m-b.High,Close=200m-b.Close}).ToArray();
    }
}
