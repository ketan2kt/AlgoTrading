using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.UnitTests;

public sealed class HeroZeroCandidatePolicyTests
{
    [Theory]
    [InlineData("CE", 79400, true)]
    [InlineData("CE", 79300, false)]
    [InlineData("CE", 79700, false)]
    [InlineData("PE", 79300, true)]
    [InlineData("PE", 79400, false)]
    [InlineData("PE", 79000, false)]
    public void DiscoveryPrunesOnlyStrikesAlreadyIneligibleForSelection(string side, decimal strike, bool eligible)
    {
        Assert.Equal(eligible, HeroZeroCandidatePolicy.IsEligibleStrike(side, strike, 79345m, 250m));
        var candidate = Candidate("OPTION", side, 20m, 19.8m, 20.2m, 1000m, 1000m, 1m,
            new DateOnly(2026, 11, 5), strike);
        Assert.Equal(eligible, HeroZeroCandidatePolicy.Select([candidate], side, 20m, 15m, 79345m, 250m) is not null);
    }

    [Fact]
    public void FinalRevalidationRejectsAgedAndFutureQuotesWithoutInventingSourceTime()
    {
        var now = new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);
        Assert.True(HeroZeroCandidatePolicy.IsFreshQuote(null, now, now));
        Assert.False(HeroZeroCandidatePolicy.IsFreshQuote(null, now.AddSeconds(-31), now));
        Assert.False(HeroZeroCandidatePolicy.IsFreshQuote(now.AddSeconds(-31).ToUnixTimeMilliseconds(), now, now));
        Assert.False(HeroZeroCandidatePolicy.IsFreshQuote(now.AddSeconds(1).ToUnixTimeMilliseconds(), now, now));
        Assert.True(HeroZeroCandidatePolicy.IsFreshQuote(now.AddSeconds(-30).ToUnixTimeMilliseconds(), now, now));
        Assert.True(HeroZeroCandidatePolicy.IsFreshQuote(now.AddSeconds(-10).ToUnixTimeSeconds(), now, now));
        Assert.False(HeroZeroCandidatePolicy.IsFreshQuote(now.AddSeconds(-31).ToUnixTimeSeconds(), now, now));
    }

    [Fact]
    public void DefaultsUseLateExpansionWindowAndMarketSpecificAtmCaps()
    {
        var options = new HeroZeroOptions();

        Assert.Equal("14:25", options.EntryWindowStart);
        Assert.Equal("15:00", options.EntryCutoff);
        Assert.Equal(5, options.ManagementIntervalSeconds);
        Assert.Equal(30, options.ScanIntervalSeconds);
        Assert.Equal(100m, options.NiftyMaximumStrikeDistance);
        Assert.Equal(250m, options.SensexMaximumStrikeDistance);
        Assert.False(IndexEntryWindowPolicy.AllowsEntry(
            new TimeOnly(14, 24, 59), new TimeOnly(14, 25), new TimeOnly(15, 0)));
        Assert.True(IndexEntryWindowPolicy.AllowsEntry(
            new TimeOnly(14, 25), new TimeOnly(14, 25), new TimeOnly(15, 0)));
    }

    [Fact]
    public void SelectBalancesPremiumLiquidityOiAndVolume()
    {
        var expiry = new DateOnly(2026, 8, 26);
        var selected = HeroZeroCandidatePolicy.Select([
            Candidate("NIFTY-A", "CE", 20m, 19.8m, 20.2m, 5000m, 3000m, 200m, expiry),
            Candidate("NIFTY-B", "CE", 19m, 16m, 22m, 20000m, 10000m, 500m, expiry)
        ], "CE", 20m, 15m);

        Assert.NotNull(selected);
        Assert.Equal("NIFTY-A", selected.Symbol);
    }

    [Fact]
    public void SelectUsesValidLtpVolumeAndOiWhenMarketDepthIsUnavailable()
    {
        var expiry = new DateOnly(2026, 8, 26);
        var selected = HeroZeroCandidatePolicy.Select([
            Candidate("NO-DEPTH", "PE", 20m, 0m, 0m, 1000m, 1000m, 1m, expiry),
            Candidate("WIDE", "PE", 20m, 10m, 30m, 1000m, 1000m, 1m, expiry)
        ], "PE", 20m, 15m);

        Assert.NotNull(selected);
        Assert.Equal("NO-DEPTH", selected.Symbol);
        Assert.Null(selected.SpreadPercent);
        Assert.False(selected.MarketDepthAvailable);
    }

    [Fact]
    public void SelectRejectsOneSidedOrWideMarketDepth()
    {
        var expiry = new DateOnly(2026, 8, 26);
        var selected = HeroZeroCandidatePolicy.Select([
            Candidate("ONE-SIDED", "PE", 20m, 0m, 20m, 1000m, 1000m, 1m, expiry),
            Candidate("WIDE", "PE", 20m, 10m, 30m, 1000m, 1000m, 1m, expiry)
        ], "PE", 20m, 15m);

        Assert.Null(selected);
    }

    [Fact]
    public void PairSelectionFindsBalancedAlternativeInsteadOfIndependentlyBestLegs()
    {
        var expiry = new DateOnly(2026, 12, 8);
        var inputs = new[]
        {
            Candidate("CE-BEST", "CE", 20m, 19.9m, 20m, 1000m, 1000m, 1m, expiry, 26000m),
            Candidate("CE-MATCH", "CE", 24m, 23.9m, 24m, 1000m, 1000m, 1m, expiry, 26050m),
            Candidate("PE", "PE", 26m, 25.9m, 26m, 1000m, 1000m, 1m, expiry, 25950m)
        };
        Assert.Equal("CE-BEST", HeroZeroCandidatePolicy.Select(inputs, "CE", 20m, 15m)!.Symbol);
        var pair = HeroZeroCandidatePolicy.SelectPair(inputs, 20m, 15m, .55m, 25m);
        Assert.NotNull(pair);
        Assert.Equal("CE-MATCH", pair.Call.Symbol);
        Assert.Equal("PE", pair.Put.Symbol);
    }

    [Theory]
    [InlineData(20, 20, true)]
    [InlineData(20, 25, true)]
    [InlineData(25, 20, true)]
    [InlineData(20, 25.01, false)]
    [InlineData(30.6, 6.3, false)]
    public void BalanceUsesCheaperLegAsReference(decimal callPrice, decimal putPrice, bool allowed)
    {
        var expiry = new DateOnly(2026, 12, 8);
        var call = HeroZeroCandidatePolicy.Select([Candidate("CE", "CE", callPrice, callPrice, callPrice,
            1000m, 1000m, 1m, expiry)], "CE", 20m, 15m);
        var put = HeroZeroCandidatePolicy.Select([Candidate("PE", "PE", putPrice, putPrice, putPrice,
            1000m, 1000m, 1m, expiry)], "PE", 20m, 15m);
        Assert.Equal(allowed, HeroZeroCandidatePolicy.IsBalancedPair(call, put, 25m));
    }

    [Fact]
    public void PairSelectionRejectsUnknownDepthExpiryMismatchAndMismatchedLots()
    {
        var expiry = new DateOnly(2026, 12, 8);
        var call = Candidate("CE", "CE", 20m, 19.9m, 20m, 1000m, 1000m, 1m, expiry);
        var put = Candidate("PE", "PE", 20m, 19.9m, 20m, 1000m, 1000m, 1m, expiry);
        Assert.Null(HeroZeroCandidatePolicy.SelectPair([call, put with { Bid = 0m, Ask = 0m }], 20m, 15m, .55m, 25m));
        Assert.Null(HeroZeroCandidatePolicy.SelectPair([call, put with { Expiry = expiry.AddDays(1) }], 20m, 15m, .55m, 25m));
        Assert.Null(HeroZeroCandidatePolicy.SelectPair([call, put with { LotSize = 20 }], 20m, 15m, .55m, 25m));
    }

    [Fact]
    public void PairSelectionRejectsInvalidImbalanceLimit()
    {
        var expiry = new DateOnly(2026, 12, 8);
        var call = Candidate("CE", "CE", 20m, 19.9m, 20m, 1000m, 1000m, 1m, expiry);
        var put = Candidate("PE", "PE", 20m, 19.9m, 20m, 1000m, 1000m, 1m, expiry);
        Assert.Null(HeroZeroCandidatePolicy.SelectPair([call, put], 20m, 15m, .55m, -1m));
        Assert.Null(HeroZeroCandidatePolicy.SelectPair([call, put], 20m, 15m, .55m, 101m));
    }

    [Fact]
    public void RepricedPairMustStillBeBalancedBeforeOpening()
    {
        var expiry = new DateOnly(2026, 12, 8);
        var call = Candidate("CE", "CE", 20m, 19.9m, 20m, 1000m, 1000m, 1m, expiry);
        var put = Candidate("PE", "PE", 21m, 20.9m, 21m, 1000m, 1000m, 1m, expiry);
        Assert.NotNull(HeroZeroCandidatePolicy.SelectPair([call, put], 20m, 15m, .55m, 25m));
        Assert.Null(HeroZeroCandidatePolicy.SelectPair([call with { Premium = 30m, Bid = 29.9m, Ask = 30m }, put], 20m, 15m, .55m, 25m));
    }

    [Theory]
    [InlineData("NIFTY", 65, 25000, 100)]
    [InlineData("SENSEX", 20, 80000, 250)]
    public void BalancedSelectionAppliesToBothExpiryMarkets(string market, int lot, decimal spot, decimal maxDistance)
    {
        var expiry = new DateOnly(2026, 12, 8);
        var call = Candidate(market+"-CE", "CE", 20m, 19.9m, 20m, 1000m, 1000m, 1m, expiry, spot+50m) with { LotSize = lot };
        var put = Candidate(market+"-PE", "PE", 21m, 20.9m, 21m, 1000m, 1000m, 1m, expiry, spot-50m) with { LotSize = lot };
        Assert.NotNull(HeroZeroCandidatePolicy.SelectPair([call, put], 20m, 15m, .55m, 25m, spot, maxDistance));
        Assert.Null(HeroZeroCandidatePolicy.SelectPair([call with { Premium=30m, Bid=29.9m, Ask=30m }, put],
            20m, 15m, .55m, 25m, spot, maxDistance));
    }

    [Theory]
    [InlineData("CE", 25100, "NEAR-CE")]
    [InlineData("PE", 24900, "NEAR-PE")]
    public void SelectKeepsHeroZeroOnTheOtmSideAndWithinTheAtmDistance(
        string optionType, decimal nearStrike, string expectedSymbol)
    {
        var expiry = new DateOnly(2026, 8, 26);
        var selected = HeroZeroCandidatePolicy.Select([
            Candidate(expectedSymbol, optionType, 20m, 19.8m, 20.2m, 5000m, 3000m, 200m,
                expiry, nearStrike),
            Candidate("TOO-FAR", optionType, 20m, 19.8m, 20.2m, 50000m, 30000m, 2000m,
                expiry, optionType == "CE" ? 25150m : 24850m),
            Candidate("WRONG-SIDE", optionType, 20m, 19.8m, 20.2m, 50000m, 30000m, 2000m,
                expiry, optionType == "CE" ? 24950m : 25050m)
        ], optionType, 20m, 15m, 25000m, 100m);

        Assert.NotNull(selected);
        Assert.Equal(expectedSymbol, selected.Symbol);
    }

    [Fact]
    public void ExpansionRejectsAnAverageSizedCandle()
    {
        var bars = Bars().Append(new StrategyPriceBar(DateTimeOffset.UtcNow,
            100m, 105m, 99m, 104m)).ToArray();

        var result = HeroZeroExpansionPolicy.Evaluate(bars);

        Assert.False(result.Permitted);
    }

    [Fact]
    public void ExpansionRequiresDecisiveBreakBeyondPriorStructure()
    {
        var bars = Bars().Append(new StrategyPriceBar(DateTimeOffset.UtcNow,
            103m, 112m, 102m, 111m)).ToArray();

        var result = HeroZeroExpansionPolicy.Evaluate(bars);

        Assert.True(result.Permitted);
    }

    private static HeroZeroCandidateInput Candidate(string symbol, string type, decimal premium,
        decimal bid, decimal ask, decimal volume, decimal oi, decimal oiChange, DateOnly expiry,
        decimal strike = 25000m) =>
        new(Guid.NewGuid(), symbol, type, strike, expiry, 65, premium, bid, ask, volume, oi, oiChange);

    private static IEnumerable<StrategyPriceBar> Bars() => Enumerable.Range(0, 9).Select(index =>
        new StrategyPriceBar(DateTimeOffset.UtcNow.AddMinutes(index - 10),
            100m + index * .2m, 105m + index * .2m, 99m + index * .2m,
            103m + index * .2m));
}
