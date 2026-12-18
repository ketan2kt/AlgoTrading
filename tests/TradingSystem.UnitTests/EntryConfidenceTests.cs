using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class EntryConfidenceTests
{
    private static readonly DateTimeOffset At = new(2026,12,17,5,20,0,TimeSpan.Zero);

    [Theory]
    [InlineData("nifty", Direction.Buy)]
    [InlineData("nifty", Direction.Sell)]
    [InlineData("sensex", Direction.Buy)]
    [InlineData("sensex", Direction.Sell)]
    public void IntradayScoresUseOnlyRemainingEvidence(string market, Direction side)
    {
        var structure = new MarketStructureQualitySnapshot(MarketStructureQualityState.CleanTrend,
            side, .7m, .2m, .8m, .6m, 1.2m, .8m, true, []);
        var state = new MarketStateAssessmentV2(side == Direction.Buy ? IntradayMarketStateV2.BullTrend :
            IntradayMarketStateV2.BearTrend, side, .9m, .7m, .1m, .2m, .6m, 1m, .6m, []);
        var premium = new PremiumResponseResult(new(At, 20, 5, market == "nifty" ? "NSE" : "BSE"),
            "Groww", 100, 110, null);
        var aligned = EntryConfidenceReview.Intraday(market, At, At, side,
            structure, state, premium, 100, 90, 110, 200, 99.9m, 100);
        Assert.Equal(100, aligned.Coverage);
        Assert.Equal(6, aligned.Factors.Count);
        var missing = EntryConfidenceReview.Intraday(market, At, At, side,
            structure, state, null, 100, 90, 110, 200, 99.9m, 100);
        Assert.Equal(82, missing.Coverage);
        Assert.Null(missing.Factors.Single(f => f.Name == "Premium response").Points);
        Assert.Equal(aligned.ToJson(), EntryConfidence.Read(aligned.ToJson())?.ToJson());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"optionProposal\":null}")]
    [InlineData("not JSON")]
    public void OldOrMalformedRecordsRemainUnscored(string? payload)
    {
        Assert.Null(EntryConfidence.Read(payload, fromProposal:true));
        Assert.Null(EntryConfidence.Read(payload));
    }
}
