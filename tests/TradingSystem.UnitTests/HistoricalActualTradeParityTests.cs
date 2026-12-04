using TradingSystem.Application.Execution;

namespace TradingSystem.UnitTests;

public sealed class HistoricalActualTradeParityTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch.AddHours(4);
    private static HistoricalReplayFill Fill(string symbol="NIFTYCE",decimal entry=100m,decimal exit=110m) =>
        new(symbol,"strategy",At,At,At.AddMinutes(5),entry,exit,10,
            (exit-entry)*10,10,(exit-entry)*10-10,"StopLoss");
    private static HistoricalActualTradeReference Reference(HistoricalReplayFill f) =>
        new(f.Symbol,f.EntryAtUtc,f.ExitAtUtc,f.EntryPrice,f.ExitPrice,f.Quantity,f.GrossPnl,f.Costs,f.NetPnl);
    private static HistoricalReplayResult Replay(params HistoricalReplayFill[] fills) =>
        new(fills,fills.Length,0,0,0,fills.Sum(x=>x.NetPnl),0,"Test observed fills");

    [Fact]
    public void ExactIndependentFillAndFeeReproductionPasses()
    {
        var fill=Fill();
        Assert.True(HistoricalActualTradeParity.Evaluate([Reference(fill)],Replay(fill)).Passed);
    }

    [Fact]
    public void DatabaseMicrosecondPrecisionDoesNotHideRealTimingDrift()
    {
        var fill = Fill() with { EntryAtUtc = At.AddTicks(8), ExitAtUtc = At.AddMinutes(5).AddTicks(7) };
        var persisted = Reference(fill) with { EntryAtUtc = At, ExitAtUtc = At.AddMinutes(5) };
        Assert.True(HistoricalActualTradeParity.Evaluate([persisted], Replay(fill)).Passed);
        Assert.False(HistoricalActualTradeParity.Evaluate([persisted], Replay(fill with
            { ExitAtUtc = fill.ExitAtUtc.AddTicks(10) })).Passed);
    }

    [Fact]
    public void MatchingGrandTotalCannotHideCompensatingTradeErrors()
    {
        var actual=new[]{Fill("A",100,110),Fill("B",100,90)};
        var modeled=new[]{Fill("A",100,120),Fill("B",100,80)};
        var check=HistoricalActualTradeParity.Evaluate(actual.Select(Reference).ToArray(),Replay(modeled));
        Assert.Equal(check.ActualNetPnl,check.ReplayNetPnl);
        Assert.False(check.Passed);
    }

    [Fact]
    public void PhantomAndOmittedTradesAreBothReported()
    {
        var check=HistoricalActualTradeParity.Evaluate([Reference(Fill("ACTUAL"))],Replay(Fill("PHANTOM")));
        Assert.Contains(check.Differences,x=>x.Contains("missing from replay"));
        Assert.Contains(check.Differences,x=>x.Contains("replay-only trade"));
    }

    [Fact]
    public void PriceTimingAndFeeDriftCannotBeCalledParity()
    {
        var actual=Fill();
        foreach(var changed in new[]{actual with{EntryPrice=100.01m},actual with{Costs=9.99m},
                    actual with{ExitAtUtc=actual.ExitAtUtc.AddSeconds(1)}})
            Assert.False(HistoricalActualTradeParity.Evaluate([Reference(actual)],Replay(changed)).Passed);
    }

    [Fact]
    public void UnsupportedPrefixAndEmptyReferenceNeverPass()
    {
        var fill=Fill();
        Assert.False(HistoricalActualTradeParity.Evaluate([Reference(fill)],Replay(fill) with{MissingExitQuoteCount=1}).Passed);
        Assert.False(HistoricalActualTradeParity.Evaluate([],Replay()).Passed);
    }
}
