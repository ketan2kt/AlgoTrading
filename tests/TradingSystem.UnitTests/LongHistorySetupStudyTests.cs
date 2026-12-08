using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class LongHistorySetupStudyTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 5, 9, 15, 0, TimeSpan.FromHours(5.5));
    private static StrategyPriceBar[] Flat(int count = 35) => Enumerable.Range(0, count).Select(i =>
        new StrategyPriceBar(Start.AddMinutes(i), 100, 100.1m, 99.7m, 99.8m)).ToArray();
    private static LongHistorySetupStudy.Signal Signal(int index, decimal stop = 99m) =>
        new("Test", Direction.Buy, index, stop, 1m, 100m, true, .5m, .3m);

    [Fact]
    public void EntryUsesTheNextOpenNotTheSignalCloseAndStopWinsAmbiguousBar()
    {
        var bars = Flat();
        bars[0] = bars[0] with { Close = 105, High = 105 };
        bars[1] = bars[1] with { High = 103, Low = 98 };
        var trade = LongHistorySetupStudy.Label("2026-01-05", "Test", bars, Signal(0), 15, 0)!;
        Assert.Equal(100m, trade.Entry);
        Assert.Equal(Start.AddMinutes(1), trade.EntryAt);
        Assert.Equal(-1m, trade.GrossR);
        Assert.Equal("StopFirst", trade.ExitReason);
        bars[1] = bars[1] with { Open = 98m, High = 100m, Low = 97m };
        Assert.Null(LongHistorySetupStudy.Label("2026-01-05", "Test", bars, Signal(0), 15, 0));
    }

    [Fact]
    public void AdverseGapAfterEntryCannotBeFilledAtTheMoreFavourableStop()
    {
        var bars = Flat();
        bars[2] = new(Start.AddMinutes(2), 98m, 98.5m, 97m, 98m);
        var trade = LongHistorySetupStudy.Label("2026-01-05", "Test", bars, Signal(0), 15, 0)!;
        Assert.Equal("StopGap", trade.ExitReason);
        Assert.Equal(-2m, trade.GrossR);
    }

    [Fact]
    public void AVisiblePreFillInvalidationIsDifferentFromMissingExecutionData()
    {
        var bars = Flat();
        Assert.False(LongHistorySetupStudy.KnownInvalidatedBeforeFill(bars, Signal(0), 0));
        bars[1] = bars[1] with { Open = 98m, High = 100m, Low = 97m };
        Assert.True(LongHistorySetupStudy.KnownInvalidatedBeforeFill(bars, Signal(0), 0));
        bars[1] = bars[1] with { OpenTimeUtc = bars[1].OpenTimeUtc.AddSeconds(30) };
        Assert.False(LongHistorySetupStudy.KnownInvalidatedBeforeFill(bars, Signal(0), 0));
    }

    [Fact]
    public void FirstThreeMeansChronologicalNotRetrospectivelyBestThree()
    {
        var bars = Flat();
        bars[7] = bars[7] with { High = 105m, Close = 104m };
        LongHistorySetupStudy.Signal[] signals = [Signal(0), Signal(2), Signal(4), Signal(6)];
        var portfolio = LongHistorySetupStudy.SelectPortfolio("2026-01-05", "Test", bars, signals, "Test", "All", 3, 1, 0);
        Assert.Equal(3, portfolio.Trades.Length);
        Assert.All(portfolio.Trades, t => Assert.True(t.GrossR < 0m));
        Assert.Equal(0, portfolio.Censored);
        Assert.Equal(2m, LongHistorySetupStudy.Label("2026-01-05", "Test", bars, signals[3], 1, 0)!.GrossR);
    }

    [Fact]
    public void AnUnresolvedPositionCannotDisappearToMakeRoomForALaterKnownWinner()
    {
        var bars = Flat();
        bars[8] = bars[8] with { OpenTimeUtc = bars[8].OpenTimeUtc.AddSeconds(30) };
        bars[11] = bars[11] with { High = 105m, Close = 104m };
        var portfolio = LongHistorySetupStudy.SelectPortfolio("2026-01-05", "Test", bars,
            [Signal(4), Signal(10)], "Test", "All", 3, 15, 0);
        Assert.Empty(portfolio.Trades);
        Assert.Equal(1, portfolio.Censored);
    }

    [Fact]
    public void FuturePricesCannotAlterAlreadyDiscoveredPatternsOrTheirFeatures()
    {
        var bars = Enumerable.Range(0, 90).Select(i =>
            new StrategyPriceBar(Start.AddMinutes(i), 100m + i, 101.2m + i, 99.8m + i, 101m + i)).ToArray();
        var original = LongHistorySetupStudy.Discover(bars).Where(s => s.Index < 50).ToArray();
        for (var i = 51; i < bars.Length; i++) bars[i] = bars[i] with { Open = 10, High = 2000, Low = 1, Close = 1500 };
        Assert.Equal(original, LongHistorySetupStudy.Discover(bars).Where(s => s.Index < 50));
        Assert.NotEmpty(original);
    }

    [Theory]
    [InlineData("nifty", 15)]
    [InlineData("bank-nifty", 12)]
    [InlineData("sensex", 12)]
    public void ExistingPatternVariantUsesMarketWarmupAndNeverReadsFutureBars(string market, int minimum)
    {
        var closes = Enumerable.Range(0, 70).Select(i => 100m + i * .3m - (i % 5 == 3 ? .7m : 0m)).ToArray();
        var bars = closes.Select((close, i) => new StrategyPriceBar(Start.AddMinutes(i),
            i == 0 ? close : closes[i - 1], Math.Max(close, i == 0 ? close : closes[i - 1]) + .2m,
            Math.Min(close, i == 0 ? close : closes[i - 1]) - .2m, close)).ToArray();
        var signals = LongHistorySetupStudy.Discover(bars, true, market);
        Assert.All(signals, signal => Assert.True(signal.Index >= minimum - 1));
        Assert.Contains(signals, signal => signal.Family == "ExistingEarlyPullback" && signal.Index < 22);
        var earlier = signals.Where(signal => signal.Index < 40).ToArray();
        for (var i = 41; i < bars.Length; i++) bars[i] = bars[i] with { Open = 1m, High = 500m, Low = .1m, Close = 400m };
        Assert.Equal(earlier, LongHistorySetupStudy.Discover(bars, true, market).Where(signal => signal.Index < 40));
    }
}
