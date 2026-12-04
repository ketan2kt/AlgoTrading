using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class EntryStudyComparisonTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static HistoricalReplayFill Fill(int minute, decimal net, string symbol = "NIFTY") =>
        new(symbol, "setup", Start.AddMinutes(minute), Start.AddMinutes(minute),
            Start.AddMinutes(minute + 1), 100m, 110m, 10, net + 5m, 5m, net, "Exit");
    private static EntryStudyComparison.Window Window(HistoricalReplayFill[] fills, int? uncertain = null) =>
        new(Start, Start.AddMinutes(10), 2, "same settings", "same input", fills,
            uncertain is { } minute ? Start.AddMinutes(minute) : null);

    [Fact]
    public void RemovedLosersAreNotSavingsUntilReplacementsAndLostWinnersAreIncluded()
    {
        var compared = EntryStudyComparison.Compare(Window([Fill(1, -100m), Fill(3, 70m), Fill(5, 30m)]),
            Window([Fill(2, -90m), Fill(5, 25m)]));
        Assert.Equal(-65m, compared.Difference);
        Assert.Equal(100m, compared.RemovedLosses);
        Assert.Equal(70m, compared.MissedWinnerNet);
        Assert.Equal(-90m, compared.ReplacementNet);
        Assert.Single(compared.Changed);
        Assert.Equal(-5m, compared.Changed[0].Difference);
    }

    [Fact]
    public void PartialRunsUseTheSameFlatPrefixInsteadOfUnequalClosedTradeTotals()
    {
        var crossing = Fill(3, 50m) with { ExitAtUtc = Start.AddMinutes(7) };
        var compared = EntryStudyComparison.Compare(Window([Fill(1, 20m), crossing], 6),
            Window([Fill(1, 25m), Fill(4, 200m)]));
        Assert.Equal(Start.AddMinutes(3), compared.End);
        Assert.Equal("CommonCompletedPrefix", compared.Scope);
        Assert.Equal(20m, compared.Before);
        Assert.Equal(25m, compared.After);
        Assert.Equal(5m, compared.Difference);
    }

    [Fact]
    public void UnsupportedUniverseIsNotAHealthyZeroTradeSession()
    {
        var compared = EntryStudyComparison.Compare(Window([]) with { Contracts = 0 }, Window([]) with { Contracts = 0 });
        Assert.False(compared.Supported);
        Assert.Equal("Unsupported", compared.Scope);
    }

    [Fact]
    public void DifferentInputsCannotBeCombinedAndFullWindowBoundaryFillIsIncluded()
    {
        Assert.Throws<InvalidDataException>(() => EntryStudyComparison.Compare(Window([]), Window([]) with { InputKey = "other" }));
        var fill = Fill(9, 100m);
        Assert.Equal(100m, EntryStudyComparison.Compare(Window([fill]), Window([fill])).Before);
    }

    [Fact]
    public void EarlierHigherNetSameOpportunityIsExplicitlyPreservedNotHiddenFromIdentityAccounting()
    {
        var old = Fill(3,70m) with {ExitAtUtc=Start.AddMinutes(6)};
        var earlier = Fill(2,90m) with {ExitAtUtc=Start.AddMinutes(5)};
        var result = EntryStudyComparison.Compare(Window([old]),Window([earlier]));
        Assert.Single(result.MissedWinners);
        Assert.Single(result.EarlierWinnerReplacements);
        Assert.Empty(result.UnmatchedWinners);
        Assert.Equal(1,result.WinnersPreserved);
        Assert.Equal(20m,result.Difference);
    }

    [Fact]
    public void EarlierLowerNetOrDifferentSizeDoesNotMasqueradeAsWinnerPreservation()
    {
        var old = Fill(3,70m) with {ExitAtUtc=Start.AddMinutes(6),OriginalQuantity=10,EntryUnits=10};
        foreach(var earlier in new[]{Fill(2,60m) with {ExitAtUtc=Start.AddMinutes(5),OriginalQuantity=10,EntryUnits=10},
                    Fill(2,90m) with {ExitAtUtc=Start.AddMinutes(5),OriginalQuantity=20,EntryUnits=20}})
        {
            var result = EntryStudyComparison.Compare(Window([old]),Window([earlier]));
            Assert.Empty(result.EarlierWinnerReplacements);
            Assert.Single(result.UnmatchedWinners);
        }
    }

    [Fact]
    public void OneLongPositionCannotBeCreditedWithPreservingSeveralSeparateWinners()
    {
        var result = EntryStudyComparison.Compare(Window([Fill(3,70m),Fill(5,60m)]),
            Window([Fill(2,90m) with {ExitAtUtc=Start.AddMinutes(7)}]));
        Assert.Empty(result.EarlierWinnerReplacements);
        Assert.Equal(2,result.UnmatchedWinners.Length);
    }
}
