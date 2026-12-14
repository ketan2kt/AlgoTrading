using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public class OptionPremiumResponseTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 14, 10, 15, 0, TimeSpan.FromHours(5.5));

    private static StrategyPriceBar[] Bars(int sign, decimal step = 8m) =>
        Enumerable.Range(0, 15).Select(i =>
        {
            var close = 25000m + i * sign * step;
            return new StrategyPriceBar(End.AddMinutes(i - 15), close, close + 5, close - 5, close);
        }).ToArray();

    private static StrategyPriceBar Print(int minutesAgo, decimal value) =>
        new(End.AddMinutes(-minutesAgo), value, value, value, value, 1);

    [Theory]
    [InlineData("nifty", InstrumentType.PutOption, -1)]
    [InlineData("bank-nifty", InstrumentType.PutOption, -1)]
    [InlineData("bank-nifty", InstrumentType.CallOption, 1)]
    public void BothSidesUseTheSameCompletedFiveMinuteComparison(string market, InstrumentType type, int sign)
    {
        var w = OptionPremiumResponsePolicy.Prepare(market, type, Bars(sign), 60, End)!;
        Assert.Equal(40m, w.IndexMove);
        Assert.Equal("NSE", w.Exchange);
        Assert.Equal(5, w.LookbackMinutes);
        Assert.Equal(10m, w.RequiredGain);
        var weak = w.Measure([Print(0, 290), Print(1, 109.95m), Print(5, 80), Print(6, 100)], "Groww");
        Assert.True(weak.Reject);
        Assert.Equal(9.95m, weak.Gain);
        Assert.True(w.Measure([Print(1, 98), Print(6, 100)], "Upstox").Reject);
        Assert.False(w.Measure([Print(1, 110), Print(6, 100)], "Groww").Reject);
    }

    [Theory]
    [InlineData(InstrumentType.CallOption, 1)]
    [InlineData(InstrumentType.PutOption, -1)]
    public void SensexRequiresTenMinutesOnTheSameContract(InstrumentType type, int sign)
    {
        var w = OptionPremiumResponsePolicy.Prepare("sensex", type, Bars(sign), 60, End)!;
        Assert.Equal("BSE", w.Exchange);
        Assert.Equal(10, w.LookbackMinutes);
        Assert.Equal(80m, w.IndexMove);
        Assert.Equal(20m, w.RequiredGain);
        var weak = w.Measure([Print(11, 100), Print(6, 70), Print(1, 119.95m), Print(0, 150)], "Groww");
        Assert.True(weak.Reject);
        Assert.Contains("10-minute", weak.Reason("SENSEX"));
        Assert.False(w.Measure([Print(11, 100), Print(6, 120), Print(1, 120)], "Upstox").Reject);
        var missing = w.Measure([Print(6, 120), Print(1, 119)], "Groww");
        Assert.NotNull(missing.Unavailable);
        Assert.False(missing.Reject);
        Assert.Null(OptionPremiumResponsePolicy.Prepare("sensex", type, Bars(-sign), 60, End));
    }

    [Fact]
    public void ExcludesOtherRoutesIntervalsAndInsufficientMoves()
    {
        Assert.Null(OptionPremiumResponsePolicy.Prepare("nifty", InstrumentType.CallOption, Bars(1), 60, End));
        Assert.Null(OptionPremiumResponsePolicy.Prepare("other", InstrumentType.CallOption, Bars(1), 60, End));
        Assert.Null(OptionPremiumResponsePolicy.Prepare("bank-nifty", InstrumentType.Future, Bars(-1), 60, End));
        PremiumResponseWindow? Check(StrategyPriceBar[] bars, int interval = 60) =>
            OptionPremiumResponsePolicy.Prepare("nifty", InstrumentType.PutOption, bars, interval, End);
        Assert.Null(Check(Bars(-1), 300));
        Assert.Null(Check(Bars(1)));
        Assert.Null(Check(Bars(-1, 1.99m)));
        Assert.NotNull(Check(Bars(-1, 2m)));
        Assert.Null(Check(Bars(-1)[1..]));
        var gap = Bars(-1);
        gap[^4] = gap[^5];
        Assert.Null(Check(gap));
    }

    [Fact]
    public void NoRejectionWithoutTwoValidTradedEndpoints()
    {
        var w = new PremiumResponseWindow(End, 40, 5, "NSE");
        var old = Print(6, 100);
        var current = Print(1, 102);
        foreach (var invalid in new[] { Print(7, 100), old with { Volume = 0 }, old with { Low = 104 }, Print(0, 100) })
        {
            var result = w.Measure([invalid, current], "Groww");
            Assert.False(result.Reject);
            Assert.NotNull(result.Unavailable);
        }
        Assert.False(w.Measure([old, old, current], "Groww").Reject);
    }
}
