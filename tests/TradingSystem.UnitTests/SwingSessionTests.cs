using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.UnitTests;

public sealed class SwingSessionTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 17, 12, 15, 0, TimeSpan.FromMinutes(330));
    private static readonly DateOnly Day = new(2026, 12, 17);

    [Theory]
    [InlineData("NIFTY", "CE")]
    [InlineData("NIFTY", "PE")]
    [InlineData("SENSEX", "CE")]
    [InlineData("SENSEX", "PE")]
    public void FreshMiddayRejectionNeedsIndexAndContractConfirmation(string market, string right)
    {
        var close = market == "NIFTY" ? 1008 : 1002;
        var prior = Enumerable.Range(-20, 20).Select(i => new SwingDay(Day.AddDays(i), 1005, 1040, 990, 1005)).ToArray();
        var bars = Enumerable.Range(0, 12).Select(i => new SwingPriceBar(End.AddMinutes(15 * (i - 12)),
            996, i == 11 ? close + 1 : 1000, 990, i == 11 ? close : 996, 0, 15)).ToArray();
        if (right == "PE")
        {
            prior = prior.Select(d => new SwingDay(d.Date, 2000 - d.Open, 2000 - d.Low, 2000 - d.High, 2000 - d.Close)).ToArray();
            bars = bars.Select(d => new SwingPriceBar(d.At, 2000 - d.Open, 2000 - d.Low, 2000 - d.High,
                2000 - d.Close, 0, 15)).ToArray();
        }
        var signal = Assert.IsType<SwingSignal>(SwingSessionPolicy.Detect(market, prior, bars));
        Assert.Equal(right, signal.Right);
        Assert.Null(SwingSessionPolicy.Detect(market, prior, bars[..^1]));
        var contract = new SwingContract("opt", market, market == "NIFTY" ? "NSE" : "BSE", right, 1000, Day.AddDays(10), 20);
        SwingSessionScan Pick(decimal high, decimal oi) => SwingSessionPolicy.Rank(signal, End,
            new Dictionary<SwingContract, SwingMinute[]> { [contract] =
                [new(End.AddMinutes(-16), 8, high, 7, 8, 1500, 1000), new(End.AddMinutes(-1), 9, 12, 9, 10, 1200, oi)] });
        Assert.Null(Pick(10, 1100).Pick);
        if (market == "SENSEX") Assert.Null(Pick(9, 1000).Pick);
        var pick = Assert.IsType<SwingScannerRow>(Pick(9, 1100).Pick);
        var plan = new SwingPendingSetup(Day, pick, signal.Invalidation, 10, End, Day, 1, null, signal.Setup) { SessionClose = End };
        var now = End.AddMinutes(1);
        var quote = new SwingExecutableQuote(10, 9.95m, 10, 200, 200, now);
        Assert.Null(SwingAutomationPolicy.MultiplierRejection(plan, 10, signal.Spot));
        Assert.Null(SwingAutomationPolicy.EntryBlock(plan, quote, 200, now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(plan with { SessionClose = null }, quote, 200, now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(plan, quote with { Ask = 10.05m }, 200, now));
        Assert.NotNull(SwingAutomationPolicy.EntryBlock(plan, quote with { SourceAt = End.AddSeconds(-1) }, 200, End));
        Assert.False(SwingAutomationPolicy.DecisionWindow(plan, End.AddMinutes(3)));
        Assert.False(SwingAutomationPolicy.DecisionWindow(plan, End.AddDays(1)));
    }

    [Fact]
    public void MissingMinutesNeverBecomeSignalsAndFormingCandlesAreExcluded()
    {
        var rows = Enumerable.Range(-180, 180).Select(i => new SwingMinute(End.AddMinutes(i), 10, 11, 9, 10, 10, 1)).ToArray();
        var bars = SwingSessionPolicy.IndexBars([.. rows.Reverse(), new(End, 100, 110, 90, 100, 1000, 50)], End);
        Assert.Equal(12, bars.Length);
        Assert.Equal(10, bars[^1].Close);
        Assert.Empty(SwingSessionPolicy.IndexBars(rows.Skip(1), End));
        Assert.Empty(SwingSessionPolicy.IndexBars([.. rows.Skip(1), rows[1]], End));
        Assert.Empty(SwingSessionPolicy.OptionMinutes(rows[..^1], End));
        Assert.Empty(SwingSessionPolicy.OptionMinutes([.. rows, rows[^1]], End));
    }
}
