using System.Globalization;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class NativeHistoryWindowTests
{
    private static readonly DateTimeOffset Open = new(2026, 12, 15, 3, 45, 0, TimeSpan.Zero);
    private static GrowwHistoricalCandles Bars(string provider, int first, int count, int skip = -1) =>
        new(Enumerable.Range(first,count).Where(m => m != skip).Select(m => new GrowwHistoricalCandle(
            Open.AddMinutes(m).ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd'T'HH:mm:ss",
                CultureInfo.InvariantCulture), 100, 110, 90, 105, m % 2 == 0 ? 0 : 200, 100)).ToArray(),
            105, 1) { Source = provider };

    [Theory]
    [InlineData("NIFTY")]
    [InlineData("SENSEX")]
    public void FullSessionRefreshKeepsEveryClosedMinuteWithBoundedReimports(string market)
    {
        var window = new NativeHistoryWindow();
        var id = Guid.NewGuid();
        var seen = new HashSet<int>();
        var fullReads = 0;
        var before = 0;
        var after = 0;
        // 09:17:01 to 15:29:46 IST. Only count the current session, not prior days.
        for (var second = 121; second < 375 * 60; second += 15)
        {
            var now = Open.AddSeconds(second);
            var start = window.Start(market, "Upstox", "FNO", id, Open, now);
            if (start == Open.AddDays(-7)) fullReads++;
            var first = Math.Max(0, (int)(start - Open).TotalMinutes);
            var closed = second / 60;
            var history = Bars("Upstox", first, closed - first);
            window.Saved(market, "Upstox", "FNO", id, Open, now, start, history);
            seen.UnionWith(Enumerable.Range(first, history.Candles.Count));
            Assert.Equal(closed, seen.Count);
            before += closed;
            after += history.Candles.Count;
        }
        Assert.Equal(374, seen.Count);
        Assert.Equal(25, fullReads);
        Assert.Equal(280496, before);
        Assert.Equal(7832, after);
    }

    [Theory]
    [InlineData("SENSEX", "FNO")]
    [InlineData("NIFTY", "CASH")]
    public void CatchupStartsBeforeAHoleAndNeverSkipsAcrossSourcesOrContracts(string market,string segment)
    {
        var window = new NativeHistoryWindow();
        var id = Guid.NewGuid();
        var now = Open.AddMinutes(12);
        DateTimeOffset Start() => window.Start(market,"Upstox",segment,id,Open,now);
        var week = Open.AddDays(-7);
        Assert.Equal(week,Start());
        window.Saved(market,"Upstox",segment,id,Open,now,week,Bars("Groww",0,12));
        window.Saved(market,"Upstox",segment,id,Open,now,week,Bars("Upstox",0,0));
        Assert.Equal(week,Start());
        window.Saved(market,"Upstox",segment,id,Open,now,week,Bars("Upstox",0,12,7));
        Assert.Equal(Open.AddMinutes(5), Start());
        now = now.AddMinutes(3);
        window.Saved(market,"Upstox",segment,id,Open,now,Start(),Bars("Upstox",5,11));
        Assert.Equal(Open.AddMinutes(13), Start()); // forming minute excluded
        Assert.Equal(week,window.Start(market,"Groww",segment,id,Open,now));
        Assert.Equal(week,window.Start(market,"Upstox",segment,Guid.NewGuid(),Open,now));
        Assert.Equal(week.AddDays(1),window.Start(market,"Upstox",segment,id,Open.AddDays(1),now.AddDays(1)));
        now = Open.AddMinutes(27);
        Assert.Equal(week,Start());
    }
}
