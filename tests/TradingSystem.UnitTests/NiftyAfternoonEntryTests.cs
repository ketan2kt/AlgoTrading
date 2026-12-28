using TradingSystem.Application.Execution;
using TradingSystem.Application.Risk;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public class NiftyAfternoonEntryTests
{
    private static readonly DateTimeOffset Start = IndexEntrySession.Start(new DateOnly(2026, 12, 11));
    private const string Chart = "early-pullback-resumption";

    private static StrategyPriceBar[] Session(bool call = true, int minutes = 255)
    {
        // Trend until the last block. Finish two ranges away from the earlier extreme.
        return Enumerable.Range(0, minutes).Select(i =>
        {
            decimal open = 25000 + (call ? i : -i);
            decimal close = open + (call ? 1 : -1);
            return new StrategyPriceBar(Start.AddMinutes(i), open, Math.Max(open, close) + 1,
                Math.Min(open, close) - 1, close);
        }).ToArray();
    }

    private static NiftyAfternoonWindow? Prepare(StrategyPriceBar[] bars, string route = Chart,
        InstrumentType type = InstrumentType.CallOption, int seconds = 60) =>
        NiftyAfternoonEntryPolicy.Prepare(route, type, bars, seconds, Start.AddMinutes(bars.Length));

    [Theory]
    [InlineData(true, InstrumentType.CallOption)]
    [InlineData(false, InstrumentType.PutOption)]
    public void UsesClosedSessionBarsInEitherDirection(bool call, InstrumentType type)
    {
        var bars = Session(call);
        var window = Assert.IsType<NiftyAfternoonWindow>(Prepare(bars, type: type));
        Assert.Equal(6, window.Impulses);
        Assert.Equal(6, window.Continued);
        Assert.Equal(4m, window.Distance);
        Assert.Equal(3m, window.MeanRange);
        Assert.Null(Prepare(bars, type: call ? InstrumentType.PutOption : InstrumentType.CallOption));
        Assert.NotNull(Prepare(Session(call, 344), type: type));
        Assert.Null(Prepare(Session(call, 345), type: type));
        Assert.Null(Prepare(Session(call, 254), type: type));
    }

    [Fact]
    public void ExemptsForecastOiHedgesAndWrongIntervals()
    {
        var bars = Session();
        foreach (var id in new[] { NiftyForecastPolicy.Interest, NiftyForecastPolicy.Forecast, "selective-hedge-" + Chart })
            Assert.Null(Prepare(bars, id));
        Assert.Null(Prepare(bars, seconds: 300));
        Assert.Null(Prepare(bars, type: InstrumentType.Future));
        Assert.Null(Prepare(bars[1..]));
        bars[^100] = bars[^99];
        Assert.Null(Prepare(bars));
    }

    [Fact]
    public void DoesNotChaseDistantExtremeOrTreatOneThirdAsMoreThanOneThird()
    {
        var bars = Session();
        bars[^60] = bars[^60] with { High = bars[^1].Close + 6 };
        Assert.NotNull(Prepare(bars));
        bars[^60] = bars[^60] with { High = bars[^1].Close + 6.01m };
        Assert.Null(Prepare(bars));
        bars = Session();
        for (int i = 1; i <= 4; i++)
        {
            var index = bars.Length - 1 - i * 15;
            var close = bars[index - 10].Close;
            bars[index] = bars[index] with { Close = close, Low = close };
            if (i == 3) Assert.NotNull(Prepare(bars));
        }
        Assert.Null(Prepare(bars));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public void UsesDatedTenLotReferenceWithoutChangingApprovedExposure(int lots)
    {
        var sized = OptionRiskBudgetPolicy.Size(150, 135, 65, lots, "NSE");
        var risk = new RiskDecisionResult(true, sized.Quantity, 135m, 165m, [], sized.PlannedLoss, sized.Quantity * 150m);
        Assert.Equal(lots == 5, risk.RiskAmount < 10_000m);
        Assert.Equal(10_009.64m, NiftyAfternoonEntryPolicy.ReferenceLoss(150, 135, 65));
        Assert.True(NiftyAfternoonEntryPolicy.Reject(15m, 150m, risk, 65));
        Assert.False(NiftyAfternoonEntryPolicy.Reject(null, 150m, risk, 65));
        Assert.False(NiftyAfternoonEntryPolicy.Reject(14.99m, 150m, risk, 65));
        Assert.False(NiftyAfternoonEntryPolicy.Reject(15m, 150m, risk with { FinalStopLoss = 135.05m }, 65));
        Assert.False(NiftyAfternoonEntryPolicy.Reject(15m, 150m, risk, 50));
        Assert.False(NiftyAfternoonEntryPolicy.Reject(15m, 150m, risk with { Approved = false }, 65));
        Assert.Equal(lots * 65, risk.ApprovedQuantity);
        Assert.Equal(sized.PlannedLoss, risk.RiskAmount);
        Assert.Equal(135m, risk.FinalStopLoss);
    }
}
