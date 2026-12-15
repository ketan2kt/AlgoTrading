using TradingSystem.Application.Diagnostics;

namespace TradingSystem.UnitTests;

public class DailyStrategyReviewTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 4, 0, 0, TimeSpan.Zero);
    private static DailyCapitalTrade Position(string index, int minute, int? end, int net, string side = "CE",
        string setup = "Continuation")
    {
        var at = Start.AddMinutes(minute);
        return new(new(index, "Paper", Guid.NewGuid(), null, index + side, setup,
            "Buy", 30, 100, 101, at, end.HasValue ? Start.AddMinutes(end.Value) : null,
            end.HasValue ? "Closed" : "Open", null, net+10, 10, net, null, null, null, null),
            [new(at, "Entry", 60, 100), new(at.AddSeconds(15), "Partial", 30, 102)]);
    }

    [Fact]
    public void GroupsReconcileAndDoNotUseFutureReturnsOrOtherStrategies()
    {
        var first = Position("NIFTY",0,1,70);
        var open = Position("BANK-NIFTY",1,null,500);
        var second = Position("Nifty",3,4,-90);
        var third = Position("NIFTY",4,7,50,"PE");
        var peer = Position("SENSEX",2,3,10);
        var other = Position("Sensex",0,2,80,setup:"Hero Zero|pair");
        var review = DailyStrategyReviewBuilder.Build([third, other, second, peer, open, first],
            new Dictionary<Guid,DailyEntryReceipt>(),true);
        Assert.Equal(40m,review.Regular.Net);
        Assert.Equal(40m,review.Regular.Costs);
        Assert.Equal(80m,review.Other.Net);
        Assert.Equal(5,review.UnverifiedSizes);
        Assert.Equal(-90m,review.ByExposure.Single(b => b.Name == "Overlap after win").Net);
        Assert.Equal("Bank Nifty", Assert.Single(review.Entries.Single(x => x.TradeId == second.Trade.TradeId).AlreadyOpen!));
        Assert.Equal("After loss",review.Entries[^1].Sequence);
        Assert.Empty(review.Entries[^1].AlreadyOpen!);
        Assert.Null(review.Entries.Single(e => e.Market == "Bank Nifty").ClosedNet);
        foreach (var groups in new[] {review.BySetup,review.BySequence,review.ByExposure})
        {
            Assert.Equal(4,groups.Sum(b=>b.Trades));
            Assert.Equal(40m,groups.Sum(b=>b.Net));
        }
    }

    [Theory]
    [InlineData("SENSEX")]
    [InlineData("NIFTY")]
    [InlineData("BankNifty")]
    public void SizeUsesOriginalFillNotRemainingOrAdvisory(string index)
    {
        var t = Position(index,0,1,30);
        DailyStrategyEntry Check(string json) => Assert.Single(DailyStrategyReviewBuilder.Build([t],
            new Dictionary<Guid,DailyEntryReceipt>{{t.Trade.TradeId,new(Start,json)}},true).Entries);
        var e = Check("""{"entryReview":{"setup":"Pullback","Regime":"Trend","approvedUnits":60,"lotSize":15,"configuredLots":4,"advisoryFraction":0.5,"plannedRisk":390}}""");
        Assert.Equal("Matched",e.SizeStatus);
        Assert.Equal(60,e.ConfiguredUnits);
        Assert.Equal(60,e.FilledUnits);
        Assert.Equal(.5m,e.AdvisoryFraction);
        Assert.True(e.FullSizeDespiteSuggestion);
        Assert.False(Check("""{"entryReview":{"approvedUnits":60,"lotSize":15,"configuredLots":8,"advisoryFraction":0.5}}""").FullSizeDespiteSuggestion);
        Assert.Equal(390m,e.PlannedRisk);
        Assert.Equal("Trend",e.Regime);
        Assert.Equal("Pullback",e.Setup);
        Assert.Equal("Mismatch",Check("""{"riskBudget":{"Quantity":30}}""").SizeStatus);
        Assert.Equal("Mismatch",Check("""{"entryReview":{"approvedUnits":60,"lotSize":15,"configuredLots":2}}""").SizeStatus);
        Assert.Equal("Unverified",Check("invalid").SizeStatus);
    }

    [Fact]
    public void MissingEvidenceAndSimultaneousEntriesAreNotLabelledIndependent()
    {
        var first = Position("Nifty",0,1,10);
        var peer = Position("Sensex",0,1,10);
        var none = new Dictionary<Guid,DailyEntryReceipt>();
        var tied = DailyStrategyReviewBuilder.Build([peer,first],none,true);
        Assert.All(tied.Entries,e=>Assert.Null(e.AlreadyOpen));
        Assert.NotNull(DailyStrategyReviewBuilder.Build([first],none,false).ExposureWarning);
        Assert.Null(Assert.Single(DailyStrategyReviewBuilder.Build([first with {EvidenceComplete=false}],none,true).Entries).FilledUnits);
        var missing = DailyStrategyReviewBuilder.Build([first with {Events=[]},peer],none,true,true);
        Assert.NotNull(missing.ExposureWarning);
        Assert.All(missing.Entries,e=>Assert.Equal("Unverified",e.Sequence));
        Assert.Empty(DailyStrategyReviewBuilder.Build([],none,true).Entries);
    }
}
