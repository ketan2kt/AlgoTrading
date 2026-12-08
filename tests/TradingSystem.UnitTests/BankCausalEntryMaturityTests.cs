using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.UnitTests;

public sealed class BankCausalEntryMaturityTests
{
    // Native completed Nov26 bars through09:32 only. No option outcomes or
    // subsequent candles determine these entry-policy assertions.
    private static StrategyPriceBar[] Bars(bool mirror)
    {
        (decimal O, decimal H, decimal L, decimal C)[] rows = [
            (63696.25m,63751m,63580.85m,63584.75m),(63549.8m,63756.15m,63499.5m,63718.35m),
            (63721.25m,63785.95m,63692.95m,63778.3m),(63784.2m,63891.9m,63777.8m,63834.2m),
            (63861.25m,63888.1m,63769.45m,63776.2m),(63786.45m,63880.8m,63786.45m,63816.3m),
            (63812.9m,63879.65m,63812.9m,63876.7m),(63856.4m,63864.65m,63804.25m,63804.25m),
            (63807.35m,63821.1m,63737.9m,63737.9m),(63746.7m,63746.7m,63677.85m,63679.1m),
            (63690.4m,63745.55m,63678.65m,63686.5m),(63690.6m,63725.85m,63666.5m,63693.2m),
            (63697.7m,63767m,63697.7m,63767m),(63764.9m,63772.75m,63713.85m,63713.85m),
            (63709.95m,63800.05m,63688.55m,63795.95m),(63793m,63874.75m,63793m,63874.75m),
            (63866.15m,63888.3m,63837.25m,63888.3m),(63885.6m,63956.9m,63885.6m,63955.3m)];
        var start = new DateTimeOffset(2026,11,26,3,45,0,TimeSpan.Zero);
        return rows.Select((r,i) => mirror ? new StrategyPriceBar(start.AddMinutes(i),
            127400m-r.O,127400m-r.L,127400m-r.H,127400m-r.C) :
            new StrategyPriceBar(start.AddMinutes(i),r.O,r.H,r.L,r.C)).ToArray();
    }

    private static decimal Atr(StrategyPriceBar[] bars)
    {
        var recent = bars.TakeLast(15).ToArray();
        return recent.Skip(1).Select((b,i) => Math.Max(b.High-b.Low,
            Math.Max(Math.Abs(b.High-recent[i].Close),Math.Abs(b.Low-recent[i].Close)))).Average();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EarlierResumptionCannotBeReusedAsFreshAcceptanceAfterTheMoveHasExtended(bool mirror)
    {
        var bars=Bars(mirror); var side=mirror?Direction.Sell:Direction.Buy;
        Assert.Null(SharedMarketContextPolicy.Analyze(bars).Direction);
        Assert.True(SessionMoveQualityPolicy.Evaluate(bars,side,Atr(bars)).Permitted);
        Assert.False(SessionMoveQualityPolicy.Evaluate(bars,side,Atr(bars),requireCausalPullback:true).Permitted);
        var earlier=bars.Take(15).ToArray();
        Assert.True(SessionMoveQualityPolicy.Evaluate(earlier,side,Atr(earlier),requireCausalPullback:true).Permitted);
    }
}
