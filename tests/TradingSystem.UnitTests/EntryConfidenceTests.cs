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
    public void MeasuresPressureOnThesisSideAndUsesOnlyQualifiedEvidence(string market, Direction side)
    {
        var structure = new MarketStructureQualitySnapshot(MarketStructureQualityState.CleanTrend,
            side, .7m, .2m, .8m, .6m, 1.2m, .8m, true, []);
        var state = new MarketStateAssessmentV2(side == Direction.Buy ? IntradayMarketStateV2.BullTrend :
            IntradayMarketStateV2.BearTrend, side, .9m, .7m, .1m, .2m, .6m, 1m, .6m, []);
        var premium = new PremiumResponseResult(new(At, 20, 5, market == "nifty" ? "NSE" : "BSE"),
            "Groww", 100, 110, null);
        var frame = new PressureWindow("Upstox","FUT", At, At.AddSeconds(-1),
            side == Direction.Buy ? 70 : 30, 50, 50, 50, 30, 90, 1, "High") { Market = market };
        EntryConfidence Score(PressureWindow p) => EntryConfidenceReview.Intraday(market, At, At, side,
            structure, state, p, premium, 100, 90, 110, 200, 99.9m, 100);
        var aligned = Score(frame);
        Assert.Equal(100, aligned.Coverage);
        Assert.Equal(7, aligned.Factors.Count);
        Assert.Equal(15, aligned.Score - Score(frame with { Buy = 100 - frame.Buy }).Score);
        foreach (var missing in new[] { frame with { EndUtc = At.AddMinutes(1) }, frame with { Samples = 1 },
            frame with { Market = market == "nifty" ? "sensex" : "nifty" } })
        {
            var result = Score(missing);
            Assert.Equal(85, result.Coverage);
            Assert.Null(result.Factors.Single(f => f.Name == "Pressure").Points);
        }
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
