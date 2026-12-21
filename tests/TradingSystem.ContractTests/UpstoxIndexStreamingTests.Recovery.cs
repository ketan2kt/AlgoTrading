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

    private sealed class WatchClock : Clock
    {
        internal Action? OnPoll;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var action = OnPoll;
            OnPoll = null;
            if (action != null) action();
            else Now = Now.AddSeconds(1);
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public void MissingCloseGetsBoundedEarlyRecoveryWithoutWaitingForQuoteHandoff(string source)
    {
        var gate = new MultiMarketPaperTradingService.CloseRecoveryGate();
        var close = IndexEntrySession.Start(Day).AddMinutes(314);
        var last = close.AddMinutes(-2);
        Assert.False(gate.Due(close.AddSeconds(1.721), last, source));
        Assert.False(gate.Due(close.AddSeconds(3.721), last.AddMinutes(1), source));
        Assert.False(gate.Due(close.AddSeconds(3.721), last.AddMinutes(-1), source));
        Assert.True(gate.Due(close.AddSeconds(3.721), last, source));
        Assert.False(gate.Due(close.AddSeconds(5.721), last, source));
        Assert.True(gate.Due(close.AddSeconds(9.721), last, source));
        Assert.False(gate.Due(close.AddSeconds(11.721), last, source));
        Assert.False(gate.Due(close.AddSeconds(21.716), last, source));
        Assert.True(gate.Due(close.AddSeconds(63.721), last.AddMinutes(1), source));
    }

    [Theory]
    [InlineData(1, "fill")]
    [InlineData(-1, "fill")]
    [InlineData(1, "occupied")]
    [InlineData(-1, "missingClose")]
    [InlineData(1, "cancel")]
    [InlineData(-1, "expired")]
    [InlineData(1, "noSecondDip")]
    [InlineData(-1, "highOffer")]
    [InlineData(1, "reconnect")]
    [InlineData(-1, "late")]
    [InlineData(1, "badAsk")]
    [InlineData(-1, "noDip")]
    [InlineData(1, "gap")]
    [InlineData(-1, "snapshot")]
    [InlineData(1, "offerMoved")]
    [InlineData(-1, "bookOnly")]
    [InlineData(-1, "otherStrike")]
    [InlineData(1, "restart")]
    [InlineData(-1, "restart")]
    [InlineData(1, "oldLow")]
    [InlineData(-1, "oldLow")]
    [InlineData(1, "reconnectRestart")]
    [InlineData(-1, "reconnectRestart")]
    [InlineData(1, "badThenGood")]
    [InlineData(-1, "badThenGood")]
    [InlineData(1, "firstLate")]
    [InlineData(-1, "firstLate")]
    [InlineData(1, "expiredMinute")]
    [InlineData(-1, "expiredMinute")]
    public async Task RecoveryUsesExactSideStrikeAndAnObservedRebound(int side, string scenario)
    {
        const int count = 30;
        var start = IndexEntrySession.Start(Day);
        var clock = new WatchClock { Now = start.AddMinutes(count) };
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
            // The fourth strike bends the price curve. The third strike can
            // trigger the signal but the second has the best eligible value.
            if (bind.SignedStrike == 80000 * side - 400) c -= 10;
            var stamp = start.AddMinutes(i);
            var volume = bind.SignedStrike > side * 80000 ? 150 : 1400;
            feed.Bar(bind.Key, stamp, stamp.AddSeconds(59), new(c-1, c+10, c-10, c, volume, 12000));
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
        var retry = scenario is "restart" or "reconnectRestart" or "badThenGood" or "firstLate" or "expiredMinute";
        if (scenario != "firstLate")
        {
            SendPrint(100, 1650, 1650.05m, binding.Key);
            SendPrint(700, scenario == "noDip" ? 1650 : 1644, 1644.05m, binding.Key, scenario != "snapshot");
        }
        if (scenario == "reconnect") feed.Disconnect();
        if (scenario == "oldLow")
            clock.OnPoll = () => SendPrint(21716, 1647, 1647.05m, binding.Key);
        else if (!retry || scenario == "badThenGood")
            SendPrint(scenario == "gap" ? 3500 : 1200, 1647, scenario is "badAsk" or "badThenGood" ? 1690 : 1647.05m,
                scenario == "otherStrike" ? bindings[0].Key : binding.Key);
        if (retry) clock.OnPoll = () =>
        {
            if (scenario == "reconnectRestart") feed.Disconnect();
            SendPrint(21716, 1650, 1650.05m, binding.Key);
            SendPrint(22216, 1644, 1644.05m, binding.Key);
            SendPrint(scenario == "expiredMinute" ? 60000 : 22716, 1647, 1647.05m, binding.Key);
        };
        if (scenario == "late") clock.Now = plan.Start.AddSeconds(5);
        if (scenario == "offerMoved") SendPrint(1300, 1648, 1648.05m, binding.Key);
        if (scenario == "bookOnly") SendPrint(1200, 1647, 1648.05m, binding.Key);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var trace = new SensexContinuationFeed.WatchTrace();
        Assert.Null(await feed.WatchAsync(panel, binding, engine, plan, deadline.Token, trace));
        if (scenario == "reconnectRestart") Assert.Equal(1, trace.Reconnects);
        if (scenario == "badThenGood") Assert.Equal(1, engine.RejectedOffers);
        if (scenario == "firstLate") Assert.Equal(21716, trace.FirstMs);
        if (scenario == "oldLow")
        {
            Assert.Equal(3, trace.Prints);
            Assert.True(trace.Gaps > 0);
            Assert.True(clock.Now >= plan.Start.AddMinutes(1));
        }
        if (scenario == "expiredMinute" || !retry && scenario is not ("fill" or "occupied" or "missingClose" or "cancel" or "expired" or "noSecondDip" or "highOffer"))
        {
            Assert.Null(engine.AwaitingStrike);
            return;
        }
        Assert.Equal(80000 - 200 * side, engine.AwaitingStrike);
        var next = start.AddMinutes(count);
        binding = panel.Contracts[side * engine.AwaitingStrike!.Value];
        if (scenario != "missingClose")
            feed.Bar(binding.Key, next, next.AddSeconds(59), new(1600, 1610, 1590, 1600, 1500, 12000));
        clock.Now = next.AddMinutes(1);
        panel = Assert.IsType<SensexContinuationFeed.Panel>(feed.Snapshot(start, count + 1));
        data = data with { Cash = [.. bars, new(next, 80000, 80010, 79990, 80000)],
            Nifty = [.. peer, peer[^1]], Chain = panel.Prices };
        if (scenario == "cancel") engine.Cancel();
        if (scenario == "expired") data = data with { DaysToExpiry = 1 };
        var attempt = engine.BeginMinute(data, count + 1, scenario == "occupied", .05m);
        Assert.Null(engine.AwaitingStrike);
        if (scenario is "occupied" or "missingClose" or "cancel" or "expired")
        {
            Assert.Null(attempt);
            return;
        }
        plan = Assert.IsType<EntryPlan>(attempt);
        Assert.Equal(RecoveryStage.Rebound, plan.Stage);
        Assert.Equal(80000 - 200 * side, plan.Strike);
        SendPrint(100, 1600, 1600.05m, binding.Key);
        SendPrint(700, scenario == "noSecondDip" ? 1600 : 1594, 1594.05m, binding.Key);
        if (retry) clock.OnPoll = () =>
        {
            if (scenario == "reconnectRestart") feed.Disconnect();
            SendPrint(57000, 1600, 1600.05m, binding.Key);
            SendPrint(57800, 1594, 1594.05m, binding.Key);
            SendPrint(58800, 1597, 1597.05m, binding.Key);
        };
        else SendPrint(1200, 1597, scenario == "highOffer" ? 1604.05m : 1597.05m, binding.Key);
        var fill = await feed.WatchAsync(panel, binding, engine, plan, deadline.Token);
        if (scenario is "noSecondDip" or "highOffer")
        {
            Assert.Null(fill);
            return;
        }
        Assert.NotNull(fill);
        if (retry) Assert.Equal(plan.Start.AddMilliseconds(58800), fill.Tick.At);
        Assert.Equal(1597m, fill.Intent.Trigger);
        Assert.Equal(1597.05m, fill.Intent.Ask);
        Assert.False(engine.Watching);
        Assert.True(feed.Current(panel, binding, plan, fill, clock.Now));
        Assert.False(feed.Current(panel, binding, plan, fill, clock.Now.AddSeconds(3)));
        feed.Disconnect();
        Assert.False(feed.Current(panel, binding, plan, fill, clock.Now));
    }

    [Theory]
    [InlineData(1, 0, "open")]
    [InlineData(-1, 10, "open")]
    [InlineData(-1, 0, "wait")]
    [InlineData(1, 0, "noOffer")]
    [InlineData(-1, 10, "lateOffer")]
    public void RecoveryUsesCompletedSignalBarForTiming(int side, int change, string scenario)
    {
        var start = IndexEntrySession.Start(Day);
        var bars = Enumerable.Range(0, 31).Select(i =>
        {
            decimal c = 80000 + side * (i - 29) * 10;
            return new StrategyPriceBar(start.AddMinutes(i), c - 10 * side, c + 12, c - 12, c);
        }).ToArray();
        var peer = bars.Select(b => (double)b.Close / 3).ToArray();
        var chain = new Dictionary<int, Premium[]>();
        for (int j = -5; j <= 5; j++)
        {
            var path = new Premium[31];
            for (int i = 0; i <= 30; i++)
            {
                var c = 1500 + (i - 29) * 6 + 50 * j - (j == 4 ? 10 : 0);
                // An illiquid secondary strike keeps the initial watch on the scored strike.
                path[i] = new(c - 1, c + 10, c - 10, c, j == 3 ? 50 : j < 0 ? 150 : 1400, 12000);
            }
            chain[80000 * side - j * 100] = path;
        }
        var data = new SessionData(Day, 2, bars, peer, Symbols.ToDictionary(name => name, _ => peer), chain);
        var engine = new SensexContinuationEngine(ContinuationForecast.Packaged, Day);
        var signal = Assert.IsType<EntryPlan>(engine.BeginMinute(data, 30, false, .05m));
        Assert.Equal(signal.Setup.OriginalStrike, signal.Strike);
        var t = signal.Start;
        var maxAge = TimeSpan.FromSeconds(2);
        foreach (var price in new[] { 1550m, 1544m, 1547m })
        {
            t = t.AddMilliseconds(200);
            engine.Observe(new(signal.Expiry, signal.Strike, side, "Upstox", t, price, price + .05m), t, maxAge, true);
        }
        Assert.Equal(80000 * side - 200, engine.AwaitingKey);
        chain[80000 * side - 200][30] = new(1600, 1620, 1580, 1600 + change, 1400, 12000);
        var plan = Assert.IsType<EntryPlan>(engine.BeginMinute(data, 31, false, .05m));
        Assert.Equal(scenario == "wait" ? RecoveryStage.Rebound : RecoveryStage.OpeningOffer, plan.Stage);
        Assert.Equal(signal.Strike, plan.SignalStrike);
        Assert.Equal(80000 - 200 * side, plan.Strike);
        var at = plan.Start.AddMilliseconds(scenario == "lateOffer" ? 2100 : 200);
        var tick = new OptionPrint(plan.Expiry, plan.Strike, side, "Upstox", at, 1600,
            scenario == "noOffer" ? 0 : 1600.05m);
        var result = engine.Observe(tick, at, maxAge, true);
        if (scenario == "open") Assert.Equal(1600.05m, Assert.IsType<EntryIntent>(result).Ask);
        else Assert.Null(result);
        Assert.Null(engine.Observe(tick with { At = at.AddMilliseconds(50), Ask = 1600.05m },
            at.AddMilliseconds(50), maxAge, true));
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
