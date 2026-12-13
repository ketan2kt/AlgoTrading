using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.UnitTests;

public sealed class SwingMultiplierPolicyTests
{
    private static readonly DateOnly Date = new(2026, 12, 8);
    private static readonly int[] ExpiryDays = [6, 7, 14, 45, 46];
    private static readonly int[] Strikes = [1000, 1020];
    private static readonly string[] FirstStrikes = ["7:1020", "14:1020", "45:1020"];

    private static SwingSignal Rejection(string market, string right)
    {
        var days = Enumerable.Range(-20, 20).Select(i => new SwingDay(Date.AddDays(i), 1005, 1040, 990, 1005))
            .Append(new(Date, 996, 1006, 990, 1002)).ToArray();
        if (right == "PE") days = days.Select(d =>
            new SwingDay(d.Date, 2000 - d.Open, 2000 - d.Low, 2000 - d.High, 2000 - d.Close)).ToArray();
        return Assert.IsType<SwingSignal>(SwingMultiplierPolicy.Detect(market, days));
    }

    [Theory]
    [InlineData("NIFTY", "CE")]
    [InlineData("NIFTY", "PE")]
    [InlineData("SENSEX", "CE")]
    [InlineData("SENSEX", "PE")]
    [InlineData("BANKNIFTY", "CE")]
    [InlineData("BANKNIFTY", "PE")]
    public void RetestNeedsCredibleDoubleAndFreshLevelAtEntry(string market, string right)
    {
        var signal = Rejection(market, right);
        Assert.Equal(right, signal.Right);
        Assert.Equal(right == "CE" ? "RepeatedSupportReclaim" : "RepeatedResistanceRejection", signal.Setup);
        SwingContractSnapshot Quote(string key, decimal price) =>
            new(new(key, market, market == "SENSEX" ? "BSE" : "NSE", right, 1000, Date.AddDays(28), 20),
                new(Date, price, price + 2, price - 2, price, 2000, 1000));
        var good = Quote("good", 10);
        var row = Assert.Single(SwingMultiplierPolicy.Rank(signal,
        [
            Quote("too far", 55), Quote("lottery", 3),
            good with { Day = good.Day with { High = 10 } },
            good with { Day = good.Day with { OpenInterest = 199 } },
            good with { Day = good.Day with { Volume = 999 } },
            good with { Day = good.Day with { Date = Date.AddDays(1) } },
            good
        ]));
        Assert.Equal("good", row.Contract);
        Assert.True(SwingAutomationPolicy.CurrentPlan(row));
        Assert.False(SwingAutomationPolicy.CurrentPlan(row with { SpotForDouble = null }));
        Assert.Equal(market == "BANKNIFTY", row.EntryPlan!.PreserveDecisionStop);
        SwingPendingSetup pending = new(Date, row, signal.Invalidation, 10, null, Date.AddDays(1), 1, null, signal.Setup);
        Assert.Null(SwingAutomationPolicy.MultiplierRejection(pending, 10, signal.Spot));
        var faded = signal.Invalidation + (signal.Spot - signal.Invalidation) / 4;
        Assert.NotNull(SwingAutomationPolicy.MultiplierRejection(pending, 10, faded));
        Assert.False(SwingAutomationPolicy.CurrentPlan(row with { DailyRange = 0 }));
        Assert.NotNull(SwingAutomationPolicy.MultiplierRejection(pending with { LastSession = null }, 10, signal.Spot));
        Assert.NotNull(SwingAutomationPolicy.MultiplierRejection(pending, 10, signal.Invalidation));
        Assert.NotNull(SwingAutomationPolicy.MultiplierRejection(pending, 10.01m, signal.Spot));
        Assert.NotNull(SwingAutomationPolicy.MultiplierRejection(pending with { Reference = 9 }, 9.5m, signal.Spot));
        Assert.NotNull(SwingAutomationPolicy.MultiplierRejection(pending, 6.99m, signal.Spot));
    }

    [Theory]
    [InlineData("CE", 1)]
    [InlineData("PE", -1)]
    public void LockedStrikeMustRemainReachableAndAffordable(string right, int sign)
    {
        decimal Level(decimal offset) => 1000 + sign * offset;
        var row = new SwingScannerRow("weekly", right, Level(100), Date.AddDays(7), 65, 82, 57.4m, 164, 5330,
            "Candidate", SwingMultiplierPolicy.Plan("NIFTY"))
            { SignalSpot = 1000, DailyRange = 100, EntryBoundary = Level(-35), SpotForDouble = Level(200) };
        var pending = new SwingPendingSetup(Date, row, Level(-70), 82, null, Date.AddDays(1), 1, null, "test");
        string? Reject(SwingScannerRow choice, decimal offset = 0, decimal ask = 80) =>
            SwingAutomationPolicy.MultiplierRejection(pending with { Contract = choice }, ask, Level(offset));

        Assert.Null(Reject(row));
        Assert.Contains("signal close", Reject(row with { Strike = Level(101) }));
        Assert.Contains("too expensive", Reject(row, ask: 81));
        Assert.Null(Reject(row with { Strike = Level(-1) }, ask: 81));
        Assert.Null(Reject(row, -10));
        Assert.Contains("Near-expiry", Reject(row, -11));
        Assert.Null(Reject(row with { Expiry = Date.AddDays(16) }, -11));
        Assert.Contains("Too close", Reject(row with { EntryBoundary = Level(-69), Strike = 1000 }, -55));
        var extended = pending with { Invalidation = Level(-110) };
        Assert.Contains("without a pullback", SwingAutomationPolicy.MultiplierRejection(extended, 80, 1000));
        Assert.Null(SwingAutomationPolicy.MultiplierRejection(extended, 80, Level(-1)));
    }

    [Fact]
    public void DifferentExpiriesGetConsideredBeforeMoreDistantStrikes()
    {
        var s = Rejection("NIFTY", "CE");
        var contracts = ExpiryDays.SelectMany(days => Strikes.Select(k =>
            new SwingContract($"{days}:{k}", "NIFTY", "NSE", "CE", k, Date.AddDays(days), 65)));
        var selected = SwingMultiplierPolicy.Universe(s, contracts);
        Assert.Equal(6, selected.Length);
        Assert.Equal(FirstStrikes, selected.Take(3).Select(c => c.Key));
    }

    [Fact]
    public void BreakoutAloneAndUnfinishedHistoryCannotTriggerAReversal()
    {
        var days = Enumerable.Range(-20, 20).Select(i => new SwingDay(Date.AddDays(i), 100, 101, 99, 100)).ToArray();
        Assert.Null(SwingMultiplierPolicy.Detect("NIFTY", days));
        Assert.Null(SwingMultiplierPolicy.Detect("NIFTY", [.. days, new(Date, 101, 120, 101, 119)]));
        Assert.Throws<ArgumentException>(() => SwingMultiplierPolicy.Detect("SENSEX", [.. days, days[0]]));
    }

    [Theory]
    [InlineData(9, 19, false)]
    [InlineData(9, 20, true)]
    [InlineData(9, 45, true)]
    [InlineData(9, 46, false)]
    public void OnlyUseTheOpeningRecheck(int hour, int minute, bool allowed) =>
        Assert.Equal(allowed, SwingAutomationPolicy.DecisionWindow(
            new DateTimeOffset(2026, 12, 10, hour, minute, 0, TimeSpan.FromMinutes(330))));
}
