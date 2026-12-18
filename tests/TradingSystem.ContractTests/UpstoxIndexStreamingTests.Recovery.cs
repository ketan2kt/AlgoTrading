using System.Buffers.Binary;
using System.Text;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    private static readonly DateOnly Day = new(2026, 12, 18);
    private static readonly string[] Symbols = "icicibank hdfcbank sbin reliance axisbank tcs infy bhartiartl lt kotakbank".Split(' ');

    [Theory]
    [InlineData(1, "fill")]
    [InlineData(-1, "fill")]
    [InlineData(1, "reconnect")]
    [InlineData(-1, "late")]
    [InlineData(1, "badAsk")]
    [InlineData(-1, "noDip")]
    [InlineData(1, "gap")]
    [InlineData(-1, "snapshot")]
    [InlineData(1, "offerMoved")]
    [InlineData(-1, "bookOnly")]
    [InlineData(-1, "otherStrike")]
    public async Task RecoveryUsesExactSideStrikeAndAnObservedRebound(int side, string scenario)
    {
        const int count = 30;
        var start = IndexEntrySession.Start(Day);
        var clock = new FastClock { Now = start.AddMinutes(count) };
        var feed = new SensexContinuationFeed(clock);
        var bars = Enumerable.Range(0, count).Select(i =>
        {
            decimal c = 80000 + side * (i + 1 - count) * 10;
            return new StrategyPriceBar(start.AddMinutes(i), c - 10 * side, c + 12, c - 12, c);
        }).ToArray();
        var peer = bars.Select(b => (double)b.Close / 3).ToArray();
        var expiry = Day.AddDays(2);
        var bindings = Enumerable.Range(795, 11).Select(k =>
        {
            var type = side == 1 ? InstrumentType.CallOption : InstrumentType.PutOption;
            var instrument = new Instrument(Guid.NewGuid(), "BSE", $"SENSEX{k}00{side}", InstrumentSegment.FuturesAndOptions, type, start);
            instrument.UpdateBrokerMetadata($"{k}", "BSE-" + instrument.TradingSymbol, expiry, k * 100, 20, 5);
            return new SensexContinuationFeed.Binding($"BSE_FO|{k}", instrument, side * k * 100);
        }).ToArray();
        feed.Track(bindings);
        foreach (var bind in bindings)
        for (int i = 0; i < count; i++)
        {
            var c = 1500 + (i + 1 - count) * 6 + (80000 - Math.Abs(bind.SignedStrike)) * side / 2;
            var stamp = start.AddMinutes(i);
            feed.Bar(bind.Key, stamp, stamp.AddSeconds(59), new(c-1, c+10, c-10, c, 1400, 12000));
        }
        var panel = Assert.IsType<SensexContinuationFeed.Panel>(feed.Snapshot(start, count));
        var data = new SessionData(Day, 2, bars, peer, Symbols.ToDictionary(name => name, _ => peer), panel.Prices);
        var engine = new SensexContinuationEngine(ContinuationForecast.Packaged, Day);
        var plan = Assert.IsType<EntryPlan>(engine.BeginMinute(data, count, false, .05m));
        Assert.Equal(side, plan.Setup.Side);
        Assert.Equal(80000 - 300 * side, plan.Strike);
        var binding = panel.Contracts[side * plan.Strike];
        var watch = new MultiMarketPaperTradingService.RecoveryWatch(feed, panel, binding, engine, plan);
        var candidate = watch.Select(.73m).Candidate;
        Assert.Equal(side == 1 ? Direction.Buy : Direction.Sell, candidate.Direction);
        Assert.Equal(SensexContinuationEngine.Strategy, candidate.Strategy);
        Assert.Equal(MarketOptionPositionPolicy.ExitPlan("sensex", SensexLevelEntryPolicy.Pullback),
            MarketOptionPositionPolicy.ExitPlan("sensex", candidate.Strategy));
        Assert.True(MarketOptionPositionPolicy.AllowsTargetExtension(candidate.Strategy));
        void SendPrint(int ms, decimal price, decimal ask, string key, bool live = true)
        {
            clock.Now = plan.Start.AddMilliseconds(ms);
            UpstoxIndexStreamCodec.ObserveMinutes(RecoveryFrame(key, clock.Now, (double)price, (double)ask, live),
                clock.Now, null, null, continuation: feed);
        }
        SendPrint(100, 1650, 1650.05m, binding.Key);
        SendPrint(700, scenario == "noDip" ? 1650 : 1644, 1644.05m, binding.Key, scenario != "snapshot");
        if (scenario == "reconnect") feed.Disconnect();
        SendPrint(scenario == "gap" ? 3500 : 1200, 1647, scenario == "badAsk" ? 1690 : 1647.05m,
            scenario == "otherStrike" ? bindings[0].Key : binding.Key);
        if (scenario == "late") clock.Now = plan.Start.AddSeconds(5);
        if (scenario == "offerMoved") SendPrint(1300, 1648, 1648.05m, binding.Key);
        if (scenario == "bookOnly") SendPrint(1200, 1647, 1648.05m, binding.Key);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var fill = await feed.WatchAsync(panel, binding, engine, plan, deadline.Token);
        if (scenario != "fill") { Assert.Null(fill); return; }
        Assert.NotNull(fill);
        Assert.Equal(1647m, fill.Intent.Trigger);
        Assert.Equal(1647.05m, fill.Intent.Ask);
        Assert.False(engine.Watching);
        Assert.True(feed.Current(panel, binding, plan, fill, clock.Now));
        Assert.False(feed.Current(panel, binding, plan, fill, clock.Now.AddSeconds(3)));
        feed.Disconnect();
        Assert.False(feed.Current(panel, binding, plan, fill, clock.Now));
    }

    private static byte[] RecoveryFrame(string key, DateTimeOffset time, double price, double ask, bool live)
    {
        static void DoubleField(MemoryStream stream, int field, double value)
        {
            V(stream, (ulong)(field * 8 + 1));
            var bytes = new byte[8];
            BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
            stream.Write(bytes);
        }
        var stamp = (ulong)time.ToUnixTimeMilliseconds();
        using var ltpc = new MemoryStream();
        DoubleField(ltpc, 1, price); V(ltpc, 16); V(ltpc, stamp);
        using var book = new MemoryStream();
        V(book, 8); V(book, 200); DoubleField(book, 2, price - .05);
        V(book, 24); V(book, 200); DoubleField(book, 4, ask);
        using var level = new MemoryStream(); B(level, 1, book.ToArray());
        using var market = new MemoryStream(); B(market, 1, ltpc.ToArray()); B(market, 2, level.ToArray());
        V(market, 48); V(market, 30000); DoubleField(market, 7, 10000);
        using var full = new MemoryStream(); B(full, 1, market.ToArray());
        using var feed = new MemoryStream(); B(feed, 2, full.ToArray());
        using var map = new MemoryStream(); B(map, 1, Encoding.UTF8.GetBytes(key)); B(map, 2, feed.ToArray());
        using var frame = new MemoryStream(); V(frame, 8); V(frame, live ? 1UL : 0UL);
        B(frame, 2, map.ToArray()); V(frame, 24); V(frame, stamp);
        return frame.ToArray();
    }
}
