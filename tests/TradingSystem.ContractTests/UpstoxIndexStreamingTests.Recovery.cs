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

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void StrikeComparisonMustNotFreezeAPartialStrip(int side)
    {
        foreach (var r in new[] { 30, 90, 180, 300 })
        {
            var start = IndexEntrySession.Start(Day);
            var bars = Enumerable.Range(0, r).Select(i =>
            {
                decimal c = 80000 + side * (i + 1 - r) * 10;
                return new StrategyPriceBar(start.AddMinutes(i), c-10*side, c+12, c-12, c);
            }).ToArray();
            var peer = bars.Select(b => (double)b.Close / 3).ToArray();
            var atm = side * 80000;
            var chain = Enumerable.Range(-5, 11).ToDictionary(j => atm - j * 100,
                j => Enumerable.Range(0, r).Select(i =>
                {
                    var c = 1500 + (i+1-r)*6 + 50*j - (j == 4 ? 10 : 0);
                    return new Premium(c-1, c+10, c-10, c, j < 0 ? 150 : 1400, 12000);
                }).ToArray());
            var panel = new SessionData(Day, 2, bars, peer, Symbols.ToDictionary(name => name, _ => peer), chain);
            var baseline = new SensexContinuationEngine(ContinuationForecast.Packaged, Day);
            var plan = Assert.IsType<EntryPlan>(baseline.BeginMinute(panel, r, false, .05m));
            foreach (var (ms, price) in new[] { (100,1650m), (700,1644m), (1200,1647m) })
            {
                var at = plan.Start.AddMilliseconds(ms);
                baseline.Observe(new(plan.Expiry, plan.Strike, side, "Upstox", at, price, price + .05m),
                    at, TimeSpan.FromSeconds(2), true);
            }
            Assert.Equal(80000 - 200 * side, baseline.AwaitingStrike);
            foreach (var index in new[] { 0, 2, 4 })
            {
                var row = chain[atm - 100*index];
                var closed = row[^1];
                row[^1] = default;
                var engine = new SensexContinuationEngine(ContinuationForecast.Packaged, Day);
                var retry = engine.CopyBeforeSignal();
                Assert.Null(engine.BeginMinute(panel, r, false, .05m));
                Assert.True(engine.WaitingForStrike);
                row[^1] = closed;
                Assert.Equal(plan, retry.BeginMinute(panel, r, false, .05m));
            }
            chain[atm + 500][^1] = default; // Outside all comparison triples.
            var independent = new SensexContinuationEngine(ContinuationForecast.Packaged, Day);
            Assert.Equal(plan, independent.BeginMinute(panel, r, false, .05m));
            Assert.False(independent.WaitingForStrike);
        }
    }

    [Fact]
    public void NiftyRetryIsLimitedToTransientReads()
    {
        static bool Retry(Exception error) => AutomatedPaperTradingService.NiftyQuoteRecovery.Transient(error);
        Assert.True(Retry(new TimeoutException()));
        Assert.True(Retry(new HttpRequestException()));
        Assert.True(Retry(new TradingSystem.Application.Broker.GrowwApiException("book", "INCOMPLETE_BOOK")));
        Assert.True(Retry(new TradingSystem.Application.Broker.GrowwApiException("stale", "STALE_DATA")));
        Assert.False(Retry(new TradingSystem.Application.Broker.GrowwApiException("auth", null, 401)));
        Assert.False(Retry(new HttpRequestException("rate limit", null, System.Net.HttpStatusCode.TooManyRequests)));
        Assert.False(Retry(new InvalidDataException()));
    }

    [Fact]
    public void ForecastCoversRolloverAndRejectsPartialOrOverlappingWindows()
    {
        var model = ContinuationForecast.Packaged;
        Assert.True(model.Supports(new(2026, 12, 31)));
        Assert.True(model.Supports(new(2027, 1, 1)));
        Assert.True(model.Supports(new(2027, 6, 30)));
        using var resource = typeof(ContinuationForecast).Assembly.GetManifestResourceStream("SensexContinuation.Model")!;
        using var json = System.Text.Json.JsonDocument.Parse(resource);
        var columns = json.RootElement.GetProperty("columns");
        foreach (var heads in new[] { new[] { 0, 1 }, new[] { 0, 1, 1, 2 }, new[] { 0, 1, 2 } })
        {
            using var invalid = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = 1, columns, blocks = heads.Select(head => new
                {
                    head, start = 202701, end = heads.Length == 3 && head == 2 ? 202705 : 202707,
                    bias = 1, trees = new[] { new[] { new int[6] } }
                })
            }));
            Assert.Throws<InvalidDataException>(() => ContinuationForecast.Load(invalid));
        }
    }

    [Theory]
    [InlineData(-1, 2, 0, false, true)]
    [InlineData(-1, 0, 10, true, false)]
    [InlineData(-1, 1, 10, true, false)]
    [InlineData(1, 0, 6, true, true)]
    [InlineData(1, 2, 5, true, false)]
    [InlineData(1, 1, 10, false, false)]
    public void FirstReboundRequiresTheRightPutSetupOrBroadCallSupport(int side, int kind,
        int rising, bool peerUp, bool expected)
    {
        var forecast = FixedRecoveryHead(kind);
        CheckRecoveryHead(forecast, side, kind, rising, peerUp, expected);
    }

    private static ContinuationForecast FixedRecoveryHead(int kind)
    {
        // Isolate timing from changes to the monthly forecast by fixing the winning head.
        using var model = typeof(ContinuationForecast).Assembly.GetManifestResourceStream("SensexContinuation.Model")!;
        using var json = System.Text.Json.JsonDocument.Parse(model);
        var columns = json.RootElement.EnumerateObject().Single(p => p.Name.Equals("columns", StringComparison.OrdinalIgnoreCase)).Value;
        using var source = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1, columns, blocks = Enumerable.Range(0, 3).Select(head => new
            {
                head, start = 202612, end = 202701, bias = head == kind ? 1 : -1,
                trees = new[] { new[] { new int[6] } }
            })
        }));
        return ContinuationForecast.Load(source);
    }

    private static void CheckRecoveryHead(ContinuationForecast forecast, int side, int kind,
        int rising, bool peerUp, bool expected)
    {
        var engine = new SensexContinuationEngine(forecast, Day);
        var start = IndexEntrySession.Start(Day);
        var minutes = Enumerable.Range(0, 31).ToArray();
        var bars = minutes.Select(i =>
        {
            decimal c = 80000 + side * (i - 29) * 10;
            return new StrategyPriceBar(start.AddMinutes(i), c - side * 10, c + 12, c - 12, c);
        }).ToArray();
        double[] Trend(bool up) => minutes.Select(i => 1000d + (up ? i : -i)).ToArray();
        var stocks = Symbols.ToDictionary(s => s, s => Trend(Array.IndexOf(Symbols, s) < rising));
        if (rising == 5) stocks[Symbols[5]][24] = 0; // missing reference is not a rise
        var path = minutes.Select(i => new Premium(1499+6*i,1510+6*i,1490+6*i,1500+6*i,1400,12000)).ToArray();
        var data = new SessionData(Day, 2, bars, Trend(peerUp), stocks,
            new Dictionary<int,Premium[]> { [side * 80000 - 100] = path });
        var plan = Assert.IsType<EntryPlan>(engine.BeginMinute(data, 30, false, .05m));
        // An unsubscribed strike and a completed, illiquid strike may use
        // the original. A subscribed strike with an outstanding close may not.
        Assert.Equal(80000 - side * 100, plan.Strike);
        var preferred = path.ToArray();
        var panel = data with { Chain = new Dictionary<int,Premium[]>
        {
            [side * 80000 - 100] = path, [side * 80000 - 300] = preferred
        } };
        var delayed = new SensexContinuationEngine(forecast, Day);
        preferred[29] = default;
        Assert.Null(delayed.BeginMinute(panel, 30, false, .05m));
        Assert.True(delayed.WaitingForStrike);
        var illiquid = new SensexContinuationEngine(forecast, Day);
        preferred[29] = path[29] with { Volume = 50 };
        var fallback = Assert.IsType<EntryPlan>(illiquid.BeginMinute(panel, 30, false, .05m));
        Assert.Equal(plan.Strike, fallback.Strike);
        Assert.False(illiquid.WaitingForStrike);
        Assert.Equal(kind, plan.Setup.Kind);
        var first = engine.FirstOpportunity(data);
        Assert.Equal(expected, first.HasValue);
        // The time-premium winner is neither the original nor the signal contract.
        // Provide only the signed side: PE must never read the CE book.
        var strip = Enumerable.Range(0, 5).ToDictionary(j => side * 80000 - j * 100, j =>
            path.Select(p => new Premium(p.Open + 60*j, p.High + 60*j, p.Low + 60*j,
                p.Close + 60*j, j == 3 ? 150 : 1400, p.Oi)).ToArray());
        var multi = data with { Chain = strip };
        var primary = new SensexContinuationEngine(forecast, Day);
        var signal = Assert.IsType<EntryPlan>(primary.BeginMinute(multi, 30, false, .05m));
        Assert.Equal(80000 - side * 300, signal.Strike);
        var selected = primary.FirstOpportunity(multi);
        Assert.Equal(expected, selected.HasValue);
        Assert.True(primary.Watching);
        if (selected is { } early)
        {
            var p = early.Plan;
            Assert.NotSame(primary, early.Engine);
            Assert.Equal(80000 - side * 200, p.Strike);
            Assert.Equal(signal.Strike, p.SignalStrike);
            Assert.Equal(RecoveryStage.Rebound, p.Stage);
            Assert.True(p.FirstRebound);
            Assert.Equal(strip[side * p.Strike][29].Close, p.ReferenceClose);
            EntryIntent? Print(int second, int strike, decimal price)
            {
                var at = p.Start.AddSeconds(second);
                return early.Engine.Observe(new OptionPrint(p.Expiry, strike, side, "Groww", at, price, price),
                    at, TimeSpan.FromSeconds(2), true);
            }
            Assert.Null(Print(1, p.Strike, p.ReferenceClose));
            Assert.Null(Print(2, signal.Strike, p.ReferenceClose - 5));
            Assert.Null(Print(3, p.Strike, p.ReferenceClose));
            Assert.Null(Print(4, p.Strike, p.ReferenceClose - 5));
            var intent = Assert.IsType<EntryIntent>(Print(5, p.Strike, p.ReferenceClose - 2));
            Assert.Equal(p, intent.Plan);
            Assert.True(primary.Watching);
            Assert.Null(Print(6, p.Strike, p.ReferenceClose));
        }
        foreach (var r in new[] { 343, 344, 345 })
        {
            var boundary = new SensexContinuationEngine(forecast, Day);
            var count = Enumerable.Range(0, r).ToArray();
            var spot = count.Select(i =>
            {
                decimal c = 80000 + side * (i + 1 - r) * 10;
                return new StrategyPriceBar(start.AddMinutes(i), c - side * 10, c + 12, c - 12, c);
            }).ToArray();
            double[] Slope(bool up) => count.Select(i => 1000d + (up ? i : -i)).ToArray();
            var leaders = Symbols.ToDictionary(s => s, s => Slope(Array.IndexOf(Symbols, s) < rising));
            var market = new SessionData(Day, 2, spot, Slope(peerUp), leaders,
                new Dictionary<int,Premium[]> { [side * 80000 - 100] = count.Select(i => path[Math.Max(0,i+30-r)]).ToArray() });
            var watch = boundary.BeginMinute(market, r, false, .05m);
            Assert.Equal(r == 343 || r == 344 && expected, watch != null);
            Assert.Equal(r < 345 && expected, boundary.FirstOpportunity(market).HasValue);
        }
        if (!expected) return;
        Assert.True(first!.Value.Plan.FirstRebound);
        Assert.Same(engine, first.Value.Engine);
        Assert.Equal(plan.Ceiling, first.Value.Plan.Ceiling);
    }

    [Theory]
    [InlineData(Direction.Buy)]
    [InlineData(Direction.Sell)]
    public async Task NiftyRouteRetryOnlyAcceptsTheSameUnexpiredContractOnce(Direction side)
    {
        var end = IndexEntrySession.Start(Day).AddMinutes(255);
        var clock = new Clock { Now = end.AddMilliseconds(900) };
        var feed = new NiftyDecisionFeed(clock);
        feed.ObserveSpot(clock.Now, clock.Now, 25100);
        long stamp = feed.ReadSpot(clock.Now)!.Version!.Value;
        Assert.False(AutomatedPaperTradingService.NiftyRecheck.Changed(false, feed, stamp, stamp));
        feed.ResetCash();
        var changed = AutomatedPaperTradingService.NiftyRecheck.Changed(false, feed, stamp, null);
        Assert.True(changed);
        Assert.True(AutomatedPaperTradingService.NiftyRecheck.Changed(false, feed, null, stamp));
        Assert.True(AutomatedPaperTradingService.NiftyRecheck.CanRetry(changed, true, true, false));
        Assert.False(AutomatedPaperTradingService.NiftyRecheck.CanRetry(changed, false, true, false));
        Assert.False(AutomatedPaperTradingService.NiftyRecheck.CanRetry(changed, true, false, false));
        Assert.False(AutomatedPaperTradingService.NiftyRecheck.CanRetry(changed, true, true, true));
        var contract = Guid.NewGuid();
        var signal = new StrategySignal(Guid.NewGuid(), "example", "1", Guid.NewGuid(), side,
            SignalEntryType.Market, 200, 180, 220, 1, .8m, default, [], [], end, end.AddSeconds(10));
        var retry = new EntryFeedRecheck<AutomatedPaperTradingService.NiftyRecheck>(clock);
        var attempts = 0;
        await retry.RunAsync(() =>
        {
            if (++attempts == 1)
            {
                Assert.True(retry.Request(end, new(signal, contract)));
                Assert.False(retry.Request(end, new()));
            }
            else
            {
                Assert.False(retry.Request(end, new()));
                Assert.True(retry.Accepts(end));
                Assert.False(retry.Accepts(end.AddMinutes(-1)));
                var captured = Assert.IsType<AutomatedPaperTradingService.NiftyRecheck>(retry.Retry);
                Signal Saved(Guid id) => new(id, Guid.NewGuid(), signal.InstrumentId, side, 200, 180, 220,
                    .8m, end, signal.ExpiresAtUtc, id.ToString(), "{}");
                var interrupted = Saved(signal.SignalId);
                Assert.True(AutomatedPaperTradingService.NiftyRecheck.AlreadyDecided([interrupted], end, null));
                Assert.False(AutomatedPaperTradingService.NiftyRecheck.AlreadyDecided([interrupted], end, captured));
                Assert.True(AutomatedPaperTradingService.NiftyRecheck.AlreadyDecided(
                    [interrupted, Saved(Guid.NewGuid())], end, captured));
                var fresh = signal with { SignalId = Guid.NewGuid() };
                Assert.True(captured.Matches(fresh, contract, clock.Now));
                Assert.False(captured.Matches(fresh, Guid.NewGuid(), clock.Now));
                Assert.False(captured.Matches(fresh with { Direction = side == Direction.Buy ?
                    Direction.Sell : Direction.Buy }, contract, clock.Now));
                Assert.False(captured.Matches(fresh, contract, signal.ExpiresAtUtc));
                Assert.False(captured.Matches(fresh with { StrategyId = "another" }, contract, clock.Now));
                clock.Now = end.AddMinutes(1);
                Assert.False(retry.Accepts(end));
            }
            return Task.CompletedTask;
        });
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task RouteRetryCannotCrossMinuteOrRunAfterSubmissionFailure()
    {
        var close = IndexEntrySession.Start(Day).AddMinutes(258);
        var clock = new Clock { Now = close.AddSeconds(15) };
        var retry = new EntryFeedRecheck<string>(clock);
        var calls = 0;
        await retry.RunAsync(() =>
        {
            calls++;
            Assert.True(retry.Request(close, "Groww"));
            clock.Now = close.AddMinutes(1);
            return Task.CompletedTask;
        });
        Assert.Equal(1, calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new EntryFeedRecheck<string>(clock).RunAsync(() =>
        {
            calls++;
            throw new InvalidOperationException("No retry after a submission failure");
        }));
        Assert.Equal(2, calls);
    }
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
    [InlineData(1, "delayedClose")]
    [InlineData(-1, "delayedClose")]
    [InlineData(1, "lateBook")]
    [InlineData(-1, "lateBook")]
    [InlineData(1, "staleBook")]
    [InlineData(-1, "staleBook")]
    [InlineData(1, "firstSelected")]
    [InlineData(-1, "firstSelected")]
    [InlineData(1, "prematureThenFresh")]
    [InlineData(-1, "prematureThenFresh")]
    [InlineData(1, "prematureOnly")]
    [InlineData(-1, "prematureOnly")]
    public async Task RecoveryUsesExactSideStrikeAndAnObservedRebound(int side, string scenario)
    {
        const int count = 30;
        var start = IndexEntrySession.Start(Day);
        var clock = new WatchClock { Now = start.AddMinutes(count) };
        var recovery = scenario is "lateBook" or "staleBook" ? new OptionSnapshots() : null;
        var feed = new SensexContinuationFeed(clock, recovery);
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
        Action? publishLast = null;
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
            if (scenario == "delayedClose" && i == count - 1 && bind.SignedStrike == side * 80000 - 100)
            {
                publishLast = () => feed.Bar(bind.Key, stamp, clock.Now, new(c-1, c+10, c-10, c, volume, 18000));
                continue;
            }
            feed.Bar(bind.Key, stamp, stamp.AddMinutes(1), new(c-1, c+10, c-10, c, volume, 18000));
        }
        var panel = Assert.IsType<SensexContinuationFeed.Panel>(feed.Snapshot(start, count));
        var data = new SessionData(Day, 2, bars, peer, Symbols.ToDictionary(name => name, _ => peer), panel.Prices);
        bool checkSelected = scenario is "firstSelected" or "prematureThenFresh" or "prematureOnly";
        var engine = new SensexContinuationEngine(checkSelected ? FixedRecoveryHead(2) : ContinuationForecast.Packaged, Day);
        if (scenario == "delayedClose")
        {
            var prior = engine.CopyBeforeSignal();
            var observed = new SensexContinuationFeed.ObservedChain(panel);
            Assert.Null(engine.BeginMinute(data with { Chain = observed }, count, false, .05m));
            Assert.True(engine.WaitingForStrike);
            Assert.Equal(side * 80000 - 100, Assert.Single(observed.Missing));
            clock.Now = clock.Now.AddMilliseconds(615);
            Assert.NotNull(publishLast);
            publishLast!();
            panel = Assert.IsType<SensexContinuationFeed.Panel>(
                await feed.NextClosedPanelAsync(panel, start, count, observed.Missing, CancellationToken.None));
            data = data with { Chain = new SensexContinuationFeed.ObservedChain(panel) };
            engine = prior.CopyBeforeSignal();
        }
        var plan = Assert.IsType<EntryPlan>(engine.BeginMinute(data, count, false, .05m));
        Assert.Equal(side, plan.Setup.Side);
        Assert.Equal(80000 - 300 * side, plan.Strike);
        if (scenario == "delayedClose")
        {
            var onTime = new SensexContinuationEngine(ContinuationForecast.Packaged, Day);
            Assert.Equal(onTime.BeginMinute(data with { Chain = panel.Prices }, count, false, .05m), plan);
            Assert.Equal(start.AddMinutes(count), plan.Start);
            return;
        }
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
        if (checkSelected)
        {
            var first = engine.FirstOpportunity(data)!.Value;
            var choice = panel.Contracts[side * first.Plan.Strike];
            Assert.NotEqual(binding, choice);
            var dual = watch with { Early = watch with { Plan = first.Plan, Binding = choice, Engine = first.Engine } };
            SendPrint(100, 1650, 1650.05m, binding.Key);
            SendPrint(120, 1600, 1600.05m, choice.Key);
            SendPrint(200, 1644, 1644.05m, binding.Key);
            SendPrint(220, 1594, 1594.05m, choice.Key);
            if (scenario != "firstSelected") SendPrint(300, 1597, 1597.05m, choice.Key);
            SendPrint(400, 1647, 1647.05m, binding.Key);
            if (scenario == "prematureThenFresh")
            {
                SendPrint(500, 1600, 1600.05m, choice.Key);
                SendPrint(600, 1594, 1594.05m, choice.Key);
            }
            if (scenario != "prematureOnly") SendPrint(700, 1597, 1597.05m, choice.Key);
            var dualTrace = new SensexContinuationFeed.WatchTrace();
            var selected = await dual.WatchSignalAsync(dualTrace, CancellationToken.None);
            Assert.Equal(plan.Start.AddMilliseconds(400), dualTrace.Signal?.Intent.At);
            Assert.Equal(first.Plan.Strike, engine.AwaitingStrike);
            if (scenario == "prematureOnly") Assert.Null(selected);
            else
            {
                Assert.NotNull(selected);
                Assert.Equal(plan.Start.AddMilliseconds(700), selected.Intent.At);
                Assert.True(feed.Current(panel,choice,first.Plan,selected,clock.Now));
            }
            return;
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
        else if (recovery == null && (!retry || scenario == "badThenGood"))
            SendPrint(scenario == "gap" ? 3500 : 1200, 1647, scenario is "badAsk" or "badThenGood" ? 1690 : 1647.05m,
                scenario == "otherStrike" ? bindings[0].Key : binding.Key);
        if (retry) clock.OnPoll = () =>
        {
            var watching = feed.DisplayWatch(clock.Now);
            Assert.NotNull(watching);
            Assert.Equal(side > 0 ? "CE" : "PE", watching.Side);
            Assert.Equal(plan.Strike, watching.Strike);
            Assert.Null(feed.DisplayWatch(plan.Start.AddMinutes(1)));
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
        if (recovery != null)
        {
            // Two early prints already stale when the Dec 24 watch opened.
            // A subsequent recovery is synthetic, not a claim about that trade.
            clock.Now = plan.Start.AddMilliseconds(24634);
            var i = 0;
            recovery.ReadBook = (b, _) =>
            {
                var price = (++i) switch { 1 => 1650m, 2 => 1644m, _ => 1647m };
                var at = scenario == "lateBook" ? clock.Now : plan.Start.AddMilliseconds(700);
                return Task.FromResult<TradingSystem.Application.Broker.GrowwQuote?>(Book(at, price));
            };
            Assert.Null(await feed.WatchAsync(panel, binding, engine, plan, deadline.Token, trace));
            Assert.Equal(24634, trace.StartedMs);
            Assert.Equal(2, trace.Stale);
            if (scenario == "lateBook")
            {
                Assert.NotNull(engine.AwaitingStrike);
                Assert.Equal(3, trace.BookTrades);
                Assert.Equal(24634, trace.FirstMs);
                Assert.Equal("Confirmed", trace.Result);
            }
            else
            {
                Assert.Null(engine.AwaitingStrike);
                Assert.Equal(0, trace.BookTrades);
                Assert.Equal("NoFreshTrades", trace.Result);
            }
            return;
        }
        Assert.Null(await feed.WatchAsync(panel, binding, engine, plan, deadline.Token, trace));
        Assert.Null(feed.DisplayWatch(plan.Start.AddSeconds(1)));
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
            feed.Bar(binding.Key, next, next.AddMinutes(1), new(1600, 1610, 1590, 1600, 1500, 12000));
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
