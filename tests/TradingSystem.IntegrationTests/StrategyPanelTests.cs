using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    [DockerFact]
    public async Task PanelMatchesTheClosedLedgerForBothMarketsWithoutWritingAnything()
    {
        await using var f = await Fixture.CreateAsync();
        var (signal, instrument) = await f.AddNiftyAsync();
        var (position, _) = await f.AddMarketAsync("sensex");
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var stored = await db.MarketPaperPositions.SingleAsync(x=>x.Id==position.Id);
        stored.Close(110,50,"TargetHit",f.Clock.Now);
        db.PaperTradeResults.Add(new(Guid.NewGuid(),signal.Id,instrument.Id,instrument.TradingSymbol,
            100,100,99,-100,50,"{}",-150,"StopLossHit",f.Clock.Now));
        await db.SaveChangesAsync();
        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var panel = new StrategyPanelReader(db,f.Clock,cache);
        foreach (var market in new[]{"nifty","sensex"})
        {
            var start = new DateTimeOffset(f.Clock.Now.UtcDateTime.Date,TimeSpan.Zero);
            var total = await EfTradingWorkspaceReader.ReadCompletedPnlAsync(db,market,signal.InstrumentId,
                DateOnly.FromDateTime(start.Date),start,f.Clock.Now,default);
            var board = await panel.BoardAsync(market,default);
            Assert.Equal(1,board.Sessions);
            Assert.Equal(total.NetPnl,Assert.Single(board.Rows).Net);
            Assert.Empty(await panel.EntriesAsync(market,default));
        }
        Assert.False(db.ChangeTracker.HasChanges());
    }
}

public sealed class StrategyPanelTests
{
    private static readonly DateTimeOffset Close = new(2026, 12, 29, 4, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("nifty", "sensex", Direction.Buy, "CE")]
    [InlineData("sensex", "nifty", Direction.Sell, "PE")]
    public void RadarIsBoundedAndDoesNotPromoteOtherSidesOrOldMinutes(string market, string other,
        Direction side, string option)
    {
        var state = new StrategyRadar();
        var call = new StrategySignal(Guid.NewGuid(), "test", "v", Guid.NewGuid(), side,
            SignalEntryType.Market, 100, 90, 120, 2, 70, MarketRegime.RangeBound, [], [], Close, Close.AddSeconds(12));
        state.Record(market, Close, ["test"], [call], [("other",side,Close.AddSeconds(5))]);
        var frame = state.Read(market, Close);
        Assert.NotNull(frame);
        Assert.Equal(option, Assert.Single(frame.Matches).Side);
        Assert.Null(frame.Matches[0].ReadyUntilUtc);
        Assert.Null(state.Read(other,Close));
        state.Record(market,Close,["test"],[call],[("test",side,Close.AddSeconds(12))]);
        state.Record(market,Close.AddMinutes(-1),[],[],[]);
        Assert.Equal(Close.AddSeconds(12), state.Read(market,Close)!.Matches[0].ReadyUntilUtc);
        Assert.Null(state.Read(market,Close.AddMinutes(1)));
    }

    [Theory]
    [InlineData("nifty")]
    [InlineData("sensex")]
    public void RadarShowsOnlyAFreshReadingAndOnlyUsesEarlierSessionsForGaps(string market)
    {
        var day = new DateOnly(2026,12,28);
        var close = IndexEntrySession.Start(day).AddMinutes(45);
        var radar = new StrategyRadar();
        var read = new IndexSessionRead(100, 99.7m, 99.9m, 100.1m, 99.85m, "None", null);
        radar.Record(market, close, [IndexSessionRead.Recovery], [], [], read);
        Assert.Equal("Unknown", radar.Read(market, close, new(90, day))!.SessionRead!.Gap);
        Assert.Equal("Gap up", radar.Read(market, close, new(99, day.AddDays(-3)))!.SessionRead!.Gap);
        Assert.Equal("Unknown", radar.Read(market, close)!.SessionRead!.Gap);
        Assert.Null(radar.Read(market, close.AddMinutes(1)));
    }

    [Fact]
    public void RanksRealisedNetWithDrawdownsFromZeroAndFromSubsequentHigh()
    {
        var rows = StrategyPanelReader.Summarize([
            new("exploration-first:close",Close.AddMinutes(2),-90),
            new("first:open",Close,-50),
            new("first:retest",Close.AddMinutes(1),210),
            new("second",Close,-150),
            new("pair|call",Close,-30),new("pair|put",Close,50)]);
        Assert.Equal(["first","pair","second"],rows.Select(r=>r.Id).ToArray());
        Assert.Equal(70m,rows[0].Net);
        Assert.Equal(1,rows[0].Wins);
        Assert.Equal(3,rows[0].Trades);
        Assert.Equal(90m,rows[0].Drawdown);
        Assert.Equal(0m,rows[1].Drawdown);
        Assert.Equal(150m,rows[2].Drawdown);
    }
}
