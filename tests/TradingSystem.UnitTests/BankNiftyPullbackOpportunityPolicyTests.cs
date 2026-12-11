using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class BankNiftyPullbackOpportunityPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026,12,3,13,23,0,TimeSpan.FromHours(5.5));

    // Recorded Dec3 13:23–13:34 OHLC. This isolated tail has no established thesis;
    // full-session and portfolio behavior are separately checked by native replay.
    private static StrategyPriceBar[] Recorded()
    {
        decimal[][] rows =
        [
            [63107.05m,63107.05m,63081.35m,63093.2m],
            [63098.6m,63118.3m,63080.2m,63116.25m],
            [63122.95m,63158.85m,63122.3m,63158.85m],
            [63165.5m,63193.4m,63161.1m,63190.55m],
            [63195.15m,63207.35m,63183.3m,63192.1m],
            [63198m,63198m,63183.05m,63194.7m],
            [63193.6m,63206.15m,63180.95m,63180.95m],
            [63184.05m,63189.1m,63158.35m,63178.15m],
            [63178.95m,63202.75m,63176.55m,63196.25m],
            [63206.3m,63206.3m,63185.9m,63185.9m],
            [63185.55m,63190.3m,63172.55m,63190.2m],
            [63196.8m,63276.8m,63196.1m,63255.9m]
        ];
        return rows.Select((p,i) => new StrategyPriceBar(Start.AddMinutes(i),p[0],p[1],p[2],p[3])).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StretchedRetryCannotRequalifyJustBecauseAnotherCandleCloses(bool mirror)
    {
        var bars = Recorded();
        var side = mirror ? Direction.Sell : Direction.Buy;
        Assert.Equal(Direction.Buy,EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
        Assert.Null(EarlyContinuationEntryPolicy.Evaluate(bars,anchorExtensionBeforeTrigger:true).Direction);
        Assert.False(Check(bars,mirror,Start.AddMinutes(-11)).Permitted);
        var continued = bars.Append(new StrategyPriceBar(Start.AddMinutes(12),63272.05m,
            63285.05m,63270.25m,63283.7m)).ToArray();
        Assert.False(Check(continued,mirror,Start.AddMinutes(-11)).Permitted);
        Assert.Equal(BankNiftyEntryStructurePolicy.UnresetOpportunity,
            BankNiftyEntryStructurePolicy.Evaluate(OnSide(continued,mirror),side,
            30m,60,Start.AddMinutes(13),entryRoute:EarlyContinuationEntryPolicy.Strategy,
            previousSameSideExit:Start.AddMinutes(-11)).Rejection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletedPullbackAndResumptionResolveTheOldOpportunityNotAPermanentPriceCeiling(bool mirror)
    {
        var bars = Recorded().ToList();
        Add(63272.05m,63285.05m,63270.25m,63283.7m);
        Add(63283.7m,63285m,63207m,63210m);
        Assert.False(Check(bars,mirror,Start.AddMinutes(-11)).Permitted); // Pullback alone is not entry.
        Add(63210m,63227m,63208m,63225m);
        Add(63225m,63237m,63223m,63235m);
        Add(63235m,63247m,63233m,63245m);
        Assert.Equal(Direction.Buy,EarlyContinuationEntryPolicy.Evaluate(bars).Direction);
        Assert.True(Check(bars,mirror,Start.AddMinutes(-11)).Permitted);
        Add(63245m,63256m,63243m,63254m);
        Add(63254m,63267m,63252m,63265m);
        Assert.True(Check(bars,mirror,Start.AddMinutes(-11)).Permitted); // Now above old63255.90 anchor.

        void Add(decimal open,decimal high,decimal low,decimal close) =>
            bars.Add(new(Start.AddMinutes(bars.Count),open,high,low,close));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndependentRetestRetiresAnActuallyBlockedRetryWithoutReturningToOriginalQuote(bool mirror)
    {
        var bars = Recorded().ToList(); // Existing 13:34 rejected impulse; high 63276.80.
        var previousExit = Start.AddMinutes(-11);
        Assert.False(Check(bars, mirror, previousExit).Permitted);
        for (var i = 0; i < 5; i++)
        {
            var open = 63281m + i * 5m;
            Add(open, open + 6m, open - 1m, open + 5m);
            Assert.False(Check(bars, mirror, previousExit).Permitted);
        }
        Add(63306m, 63308m, 63298m, 63300m);
        Assert.False(Check(bars, mirror, previousExit).Permitted);
        Add(63301m, 63313m, 63300m, 63312m);
        Assert.True(Check(bars, mirror, previousExit).Permitted);
        Add(63312m, 63317m, 63311m, 63316m);
        Assert.True(Check(bars, mirror, previousExit).Permitted);
        void Add(decimal o, decimal h, decimal l, decimal c) =>
            bars.Add(new(Start.AddMinutes(bars.Count), o, h, l, c));
    }

    [Fact]
    public void FirstEntryAndNewPostExitOpportunityDoNotBorrowOldStretchedState()
    {
        var bars = Recorded();
        Assert.True(Check(bars,false,null).Permitted);
        Assert.True(Check(bars,false,Start.AddMinutes(12)).Permitted);
        Assert.True(Check(bars,false,Start.AddMinutes(9)).Permitted); // Base started before this exit.
        var afterGap = bars.Append(new StrategyPriceBar(Start.AddMinutes(20),63240m,63250m,63230m,63245m)).ToArray();
        Assert.True(Check(afterGap,false,Start.AddMinutes(-11)).Permitted);
        Assert.True(BankNiftyPullbackOpportunityPolicy.Evaluate(bars,Direction.Buy,300,Start.AddMinutes(-11)).Permitted);
    }

    [Fact]
    public void RestartReconstructionAndMirroringUseOnlyTheSuppliedCompletedPrefix()
    {
        var rows = Recorded();
        for (var count = 0; count <= rows.Length; count++)
        {
            var prefix = rows.Take(count).ToArray();
            var first = Check(prefix,false,Start.AddMinutes(-11));
            var restarted = Check(prefix.Select(b => b with { }).ToArray(),false,Start.AddMinutes(-11));
            Assert.Equal(first.Permitted,restarted.Permitted);
            Assert.Equal(first.Permitted,Check(prefix,true,Start.AddMinutes(-11)).Permitted);
        }
    }

    private static MarketContextAdmission Check(IReadOnlyList<StrategyPriceBar> bars,bool mirror,DateTimeOffset? exit) =>
        BankNiftyPullbackOpportunityPolicy.Evaluate(OnSide(bars,mirror),mirror ? Direction.Sell : Direction.Buy,60,exit);

    private static StrategyPriceBar[] OnSide(IReadOnlyList<StrategyPriceBar> bars,bool mirror) =>
        bars.Select(b => mirror ? b with { Open=140000-b.Open,High=140000-b.Low,
            Low=140000-b.High,Close=140000-b.Close } : b).ToArray();
}
