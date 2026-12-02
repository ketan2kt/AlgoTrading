using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.UnitTests;

public sealed class SwingAutomationPolicyTests
{
    private static DateTimeOffset At(int hour, int minute = 0, int day = 30) => new(2026,11,day,hour,minute,0,TimeSpan.FromMinutes(330));
    private static SwingPendingSetup Pending(string market = "BANKNIFTY") => new(new(2026,11,27),
        new("NSE_FO|123","CE",60000,new(2026,12,29),30,100,70,200,3000,"Candidate",SwingEntryAdmission.PlanFor(market)),
        59000,100,At(9,15),new(2026,11,30),1,70,"BaseRecovery");
    private static SwingExecutableQuote Quote(DateTimeOffset at) => new(100,99,101,600,600,at);
    [Theory]
    [InlineData(9,14,false,false)][InlineData(9,15,true,true)][InlineData(15,29,true,true)]
    [InlineData(15,30,true,false)][InlineData(15,45,true,false)][InlineData(15,46,false,false)]
    public void SessionAndExchangeWindowsAreDifferent(int h,int m,bool working,bool open)
    {Assert.Equal(working,SwingAutomationPolicy.Working(At(h,m)));Assert.Equal(open,SwingAutomationPolicy.ExchangeOpen(At(h,m)));}
    [Fact] public void WeekendDoesNotSubmit()=>Assert.False(SwingAutomationPolicy.Working(At(10,0,29)));
    [Theory]
    [InlineData(4,30,120,95,3)]
    [InlineData(4,30,59,120,1)]
    [InlineData(2,65,500,500,2)]
    [InlineData(2,65,64,500,0)]
    public void EntrySizeIsCappedToAvailableTwoSidedWholeLots(int configuredLots,int lotSize,long bidSize,long askSize,int expectedLots)
    {Assert.Equal(expectedLots,SwingAutomationPolicy.DepthLimitedLots(configuredLots,lotSize,bidSize,askSize));}
    [Theory][InlineData("NIFTY","nifty")][InlineData("BANKNIFTY","bank-nifty")][InlineData("SENSEX","sensex")]
    public void LedgerCannotBeManagedAsIntraday(string market,string desk)
    {Assert.Equal(desk,SwingAutomationPolicy.DeskMarket(market));Assert.Equal("swing-"+desk,SwingAutomationPolicy.LedgerMarket(market));}
    [Fact] public void FreshnessDepthAndWholeLotsAreMandatory()
    {
        var now=At(10);var q=Quote(now);var p=Pending();
        Assert.Null(SwingAutomationPolicy.EntryBlock(p,q,60,now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(p,q with {SourceAt=now.AddSeconds(-31)},60,now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(p,q with {SourceAt=now.AddSeconds(1)},60,now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(p,q with {BidSize=0},60,now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(p,q with {AskSize=30},60,now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(p,q with {Bid=102},60,now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(p,q,61,now));
    }
    [Fact] public void OriginalReferenceAndDecisionFloorAreNeverResetForCheaperFills()
    {
        var now=At(10);var p=Pending();
        Assert.Equal("Waiting below price ceiling",SwingAutomationPolicy.EntryBlock(p,Quote(now) with {Ask=103},60,now));
        Assert.Equal("Decision stop breached before entry",SwingAutomationPolicy.EntryBlock(p,Quote(now) with {Bid=69,Ask=70},60,now));
        Assert.Equal(70,SwingAutomationPolicy.Stop(90,70));
        Assert.Equal("Pending expired",SwingAutomationPolicy.EntryBlock(p with {Sessions=4},Quote(now),60,now));
    }
    [Fact] public void MissedIntermediateInvalidationCancelsEvenIfLatestCloseRecovered()
    {
        var days=new SwingDay[]{new(new(2026,11,28),59000,60000,58000,58500,10,0),new(new(2026,11,29),60000,61000,59000,60500,10,0)};
        Assert.True(SwingAutomationPolicy.PendingInvalidated(Pending(),days));
        Assert.False(SwingAutomationPolicy.PendingInvalidated(Pending(),days.Skip(1).ToArray()));
    }
    [Fact] public void StopAndTargetTakePriorityAndNoAfterHoursFillIsInvented()
    {
        Assert.Equal("SwingStopLoss",SwingAutomationPolicy.ExitReason(70,200,60,1,new(2026,12,29),At(10)));
        Assert.Equal("SwingTarget",SwingAutomationPolicy.ExitReason(70,200,205,1,new(2026,12,29),At(10)));
        Assert.Null(SwingAutomationPolicy.ExitReason(70,200,60,1,new(2026,12,29),At(15,35)));
        Assert.Equal("SwingTimeExit",SwingAutomationPolicy.ExitReason(70,200,100,15,new(2026,12,29),At(15,20)));
    }
}
