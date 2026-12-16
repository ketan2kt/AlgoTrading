using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    private sealed class SensexSubscriptions : IFuturesDisplaySubscriptions
    {
        public SensexPressureChain? SensexOptions { get; } =
            SensexPressureChain.FromCatalog(new(2026, 12, 7), OptionMaster());
        public IReadOnlyDictionary<string, FuturesDisplayContract> Subscriptions() => new ThreeFutures().Subscriptions();
    }

    private static IEnumerable<JsonElement> OptionMaster()
    {
        foreach (var days in new[] { -1, 11, 4 })
        foreach (var strike in Enumerable.Range(840, 11).Select(n => n * 100))
        foreach (var side in new[] { "CE", "PE" })
        {
            var id = FormattableString.Invariant($"{days + 1}{strike}{(side == "CE" ? "1" : "2")}");
            yield return JsonSerializer.SerializeToElement(new
            {
                underlying_key = "BSE_INDEX|SENSEX", underlying_symbol = "SENSEX", segment = "BSE_FO",
                instrument_key = "BSE_FO|" + id, exchange_token = id, instrument_type = side, lot_size = 20,
                strike_price = strike, expiry = At.AddDays(days).ToUnixTimeMilliseconds()
            });
        }
    }

    private static readonly DateTimeOffset OptionEnd = At.AddMinutes(5);

    private sealed class OptionSession
    {
        internal readonly Clock Time = new();
        internal readonly PeerTurnVolumeCache Leaders;
        internal readonly WorkspaceFuturesPressureCache Cache;
        internal readonly SensexPressureLeg[] Legs = new SensexSubscriptions().SensexOptions!.Around(84500).ToArray();

        internal OptionSession(int dir = 1, string fault = "", int agreeing = 10)
        {
            Leaders = new(Time);
            Cache = new(Time, Leaders);
            var contracts = Legs.ToDictionary(l => l.Key, l => new FuturesDisplayContract("sensex", l.Label, l));
            foreach (var leg in Legs) Cache.StartLeg(leg);
            for (var minute = -1; minute <= 5; minute++)
            {
                Time.Now = At.AddMinutes(minute);
                var index = 0;
                foreach (var key in PeerTurnVolumeCache.Keys)
                {
                    var i = index++;
                    if (fault == "stock" && minute == 5 && i == 9) continue;
                    var aligned = fault == "core" ? i is not (0 or 1) : i < agreeing;
                    var price = 100 + minute * (aligned ? dir : -dir);
                    UpstoxIndexStreamCodec.ObserveFutures(
                        LeaderFrame(key, Time.Now.AddMinutes(-1), 200, Time.Now, close: price),
                        Time.Now, contracts, Cache, leaders: Leaders);
                }
            }
            for (var second = -1; second < 300; second++)
            {
                var at = At.AddSeconds(second);
                foreach (var leg in Legs)
                {
                    var test = leg is { Strike: 84600, IsPut: true };
                    if (test && (fault == "stale" && second >= 291 || fault == "gap" && second is >= 60 and < 70 ||
                        fault == "missing" || fault == "warmup" && second < 60)) continue;
                    var buy = (dir > 0) != leg.IsPut;
                    if (fault == "turn" && second is >= 180 and < 240) buy = !buy;
                    if (fault == "bothBuy" || test && fault == "conflict") buy = true;
                    var quiet = test && fault == "quiet";
                    var repeat = quiet && second is >= 251 and < 264;
                    var traded = repeat ? At.AddSeconds(250) : at;
                    var counter = !quiet ? second : second >= 264 ? second - 13 : Math.Min(250,second);
                    var volume = (counter + 500) * (test && fault == "batched" ? 60 : 20);
                    UpstoxIndexStreamCodec.ObserveFutures(FullFrame(at, leg.Key, buy ? 101 : 99, volume, 20,
                        traded, repeat ? second : 10),
                        at, contracts, Cache);
                }
            }
            Time.Now = OptionEnd;
            var stamp = OptionEnd.AddSeconds(fault == "spot" ? -5 : -1);
            Cache.SensexSpot(new("sensex", 84500, "Upstox stream", stamp, stamp));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void QuietOptionCanRecoverButStillNeedsEveryLegAndStockConfirmation(int direction)
    {
        var s = new OptionSession(direction,"quiet",7);
        var frame = s.Cache.AtClose("sensex",OptionEnd);
        Assert.NotNull(frame);
        Assert.True(frame.QualifiedAt(OptionEnd));
        Assert.Equal(47,frame.Samples);
        Assert.Equal(direction > 0 ? 100 : 0,frame.Buy);
        var rejected = new OptionSession(direction,"quiet",6);
        Assert.Null(rejected.Cache.AtClose("sensex",OptionEnd));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void OnlyConfirmedSixLegPressureCanSubstituteForSensexFutures(int direction)
    {
        var s = new OptionSession(direction, agreeing: 7);
        var (window, up, groww) = s.Cache.Decision("sensex", OptionEnd, out var check);
        Assert.False(up || groww);
        Assert.Equal("Ready", check?.State);
        Assert.Equal(7, check?.Votes);
        var w = Assert.IsType<PressureWindow>(window);
        Assert.True(w.QualifiedAt(OptionEnd));
        Assert.Equal(direction > 0 ? 100 : 0, w.Buy);
        Assert.Equal(w.Buy, w.FiveMinuteBuy);
        Assert.Equal(60, w.Samples);
        Assert.Equal("sensex", w.Market);
        Assert.Contains("84500", w.Contract);
        var display = Assert.Single(s.Cache.Read("sensex")!, row => row.Minutes == 5);
        Assert.True(display.OptionsConfirmed);
        Assert.Equal(w.FiveMinuteBuy, display.BuyPercent);
        Assert.Null(s.Cache.AtClose("nifty", OptionEnd));
        // A later publication from the old minute received after the close
        // cannot retrospectively move the basket or erase a valid close.
        s.Cache.SensexSpot(new("sensex", 84900, "Upstox stream", OptionEnd.AddMilliseconds(-100), OptionEnd));
        Assert.Equal(w, s.Cache.AtClose("sensex", OptionEnd));
        s.Cache.SensexSpot(new("sensex", 84900, "Upstox stream", OptionEnd, OptionEnd));
        Assert.Equal(w, s.Cache.AtClose("sensex", OptionEnd));
        s.Time.Now = OptionEnd.AddSeconds(12).AddTicks(1);
        Assert.Null(s.Cache.AtClose("sensex", OptionEnd));
        Assert.Null(s.Cache.Read("sensex"));
    }

    [Theory]
    [InlineData("bothBuy", "OptionsDisagree")]
    [InlineData("conflict", "OptionsDisagree")]
    [InlineData("missing", null)]
    [InlineData("batched", "InsufficientVolume")]
    [InlineData("warmup", "NeedsFiveMinutes")]
    [InlineData("gap", null)]
    [InlineData("stale", "StaleTrade")]
    [InlineData("stock", "MissingStockBars")]
    [InlineData("core", "StocksDisagree")]
    [InlineData("breadth", "StocksDisagree")]
    [InlineData("spot", "MissingClosingSpot")]
    public void SixLegFallbackFailsClosed(string fault, string? expected)
    {
        var s = new OptionSession(fault: fault, agreeing: fault == "breadth" ? 6 : 10);
        Assert.Null(s.Cache.Decision("sensex", OptionEnd, out var check).Selected);
        Assert.NotNull(check);
        if (expected != null) Assert.Equal(expected, check.State);
    }

    [Theory]
    [InlineData("gap", "TradeGapOverEightSeconds", "84600PE", 2)]
    [InlineData("stock", "MissingStockBar", "BHARTIARTL", 5)]
    [InlineData("batched", "InsufficientVolume", "84600PE", 5)]
    public void DailyAnalysisRecordsCauseInstrumentAndOriginalFailedMinute(
        string fault, string reason, string leg, int minute)
    {
        var s = new OptionSession(fault: fault);
        Assert.Null(s.Cache.Decision("sensex", OptionEnd, out var check).Selected);
        var scan = new PressureObservation("sensex", Guid.NewGuid(), OptionEnd, OptionEnd, 84500,
            null, null, new("Unrated", "InsufficientPressure", null))
            { UpstoxReady = false, GrowwReady = false, SensexOptions = check };
        var result = DailyPressureReviewReader.Summarize("sensex", [scan], [scan], [], []);
        var details = Assert.Single(result.FeedDetails, d => d.Provider == "Options + stocks");
        Assert.Equal(reason, details.State);
        Assert.Contains(leg, details.LastDetail);
        Assert.Equal(At.AddMinutes(minute), details.LastBlockedMinuteEndUtc);
        Assert.Equal(0, result.OptionRescues);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QualifiedFutureWinsEvenWhenOptionsSayTheOpposite(bool upstox)
    {
        var s = new OptionSession();
        Assert.Equal(100, s.Cache.AtClose("sensex", OptionEnd)?.Buy);
        var future = Future("sensex");
        for (int i = -1; i < 300; i++)
        {
            var at = At.AddSeconds(i);
            if (upstox) s.Cache.Observe("sensex", future.TradingSymbol, "Upstox", at,
                at, 99, (i + 100) * 20, 20, at, 99, 101);
            else GrowwTick(s.Cache, future, at, i + 100);
        }
        var decision = s.Cache.Decision("sensex", OptionEnd, out var check);
        Assert.Equal(0, decision.Selected?.Buy);
        Assert.Equal(future.TradingSymbol, decision.Selected?.Contract);
        Assert.Null(check);
        s.Cache.Reset(upstox ? "Upstox" : "Groww", "sensex");
        Assert.Equal(100, s.Cache.AtClose("sensex", OptionEnd)?.Buy);
        s.Cache.Reset("Upstox");
        Assert.Null(s.Cache.AtClose("sensex", OptionEnd));
    }

    [Fact]
    public void ThinFuturesDoNotHideConfirmedOptionsButAMismatchedExpiryBlocksTheDecision()
    {
        var s = new OptionSession();
        for (int i = 291; i < 300; i++)
        {
            var at = At.AddSeconds(i);
            GrowwTick(s.Cache, Future("sensex"), at, i);
            s.Cache.Observe("sensex", "SENSEX26DECFUT", "Upstox", at, at, 99, i * 20, 20, at, 99, 101);
        }
        var decision = s.Cache.Decision("sensex", OptionEnd, out var check);
        Assert.Equal("Ready", check?.State);
        Assert.Equal(100, decision.Selected?.Buy);
        Assert.False(decision.UpstoxReady || decision.GrowwReady);
        var stamp = OptionEnd.AddSeconds(-1);
        s.Cache.Observe("sensex", "SENSEX27JANFUT", "Upstox", stamp, stamp, 99, 200, 20, stamp, 99, 101);
        Assert.Null(s.Cache.AtClose("sensex", OptionEnd));
    }

    [Fact]
    public void RotatedOrConflictingEvidenceCannotRemainQualified()
    {
        var s = new OptionSession();
        Assert.NotNull(s.Cache.AtClose("sensex", OptionEnd));
        var spare = s.Legs.First(l => l.Strike == 84300);
        s.Cache.StopLeg(spare);
        Assert.NotNull(s.Cache.AtClose("sensex", OptionEnd));
        var inner = s.Legs.First(l => l.Strike == 84400);
        s.Cache.StopLeg(inner);
        Assert.Null(s.Cache.AtClose("sensex", OptionEnd));
        s.Cache.StartLeg(inner);
        Assert.Null(s.Cache.AtClose("sensex", OptionEnd));
        s = new OptionSession();
        s.Leaders.Observe(PeerTurnVolumeCache.Keys[2], OptionEnd.AddMinutes(-1), 200, OptionEnd, 72);
        Assert.Null(s.Cache.Decision("sensex", OptionEnd, out var check).Selected);
        Assert.Equal("SBIN", check?.Leg);
        Assert.Equal("ConflictingStockBar", check?.Cause);
    }

    [Theory]
    [InlineData(1, Direction.Buy)]
    [InlineData(-1, Direction.Sell)]
    public void ConfirmedPressureIsTimingEvidenceOnlyAndReportsOneRescue(int direction, Direction expected)
    {
        var s = new OptionSession(direction, "turn");
        var frame = s.Cache.Decision("sensex", OptionEnd, out var check).Selected;
        Assert.NotNull(frame);
        var bars = Enumerable.Range(0,16).Select(i => new StrategyPriceBar(OptionEnd.AddMinutes(i-18),
            99.5m+i,101.4m+i,98.6m+i,100m+i)).ToList();
        bars.Add(new(OptionEnd.AddMinutes(-2),116m,117m,113.8m,114.5m));
        bars.Add(new(OptionEnd.AddMinutes(-1),114.6m,116m,114m,115.8m));
        if (direction < 0) bars = bars.Select(b => b with
            {Open=300m-b.Open,High=300m-b.Low,Low=300m-b.High,Close=300m-b.Close}).ToList();
        Assert.Equal(expected, FuturesPressureEntryPolicy.Turn("sensex", bars, frame)?.Direction);
        var row = new PressureObservation("sensex", Guid.NewGuid(), OptionEnd, OptionEnd, 84500, null,
            frame, PressureShadowPolicy.Evaluate(bars, OptionEnd, null, frame))
            { UpstoxReady = false, GrowwReady = false, SensexOptions = check };
        var review = DailyPressureReviewReader.Summarize("sensex", [row], [row], [], []);
        Assert.Equal(1, review.OptionRescues);
        Assert.Equal(0, review.UpstoxReady + review.GrowwReady);
        Assert.Contains(review.FeedDetails, d => d.Provider == "Options + stocks" && d.State == "Ready");
        bars[^1] = bars[^1] with { Close = bars[^1].Open };
        Assert.Null(FuturesPressureEntryPolicy.Turn("sensex", bars, frame));
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(31, true)]
    [InlineData(10, false)]
    [InlineData(10, false, true)]
    [InlineData(31, false, true)]
    public async Task PriceAndPressureSilenceAreIndependentOnASharedLeg(int seconds, bool priceFresh, bool bookActive = false)
    {
        var sub = new SensexSubscriptions();
        var clock = new Clock();
        var leaders = new PeerTurnVolumeCache(clock);
        var cache = new WorkspaceFuturesPressureCache(clock, leaders);
        var socket = new Socket();
        var factory = new Sockets(socket);
        var quotes = new WorkspaceOptionStreamCache();
        var leg = sub.SensexOptions!.Around(84500).First(l => l.Strike == 84500);
        var request = new GrowwQuoteRequest("BSE", "FNO", "SENSEX84500CE");
        quotes.SetActive("sensex", [(leg.Key, request)]);
        var stream = new UpstoxIndexStreamTransport(new Clients(new Api()), factory, clock,
            quotes, sub, cache, leaders);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        cache.SensexSpot(new("sensex", 84500, "Upstox stream", At, At));
        var t = At.AddSeconds(seconds);
        // Market price is still published but LTQ is unavailable: this
        // update must not keep the independent pressure watchdog alive.
        if (priceFresh) socket.Enqueue(FullFrame(t,leg.Key,101,320,0), true, () => clock.Now = t);
        else if (bookActive)
        {
            for (var i = 0; i <= seconds; i++)
            {
                var tick = At.AddSeconds(i);
                socket.Enqueue(FullFrame(tick,leg.Key,101,320,20,At,100+i), true, () => clock.Now = tick);
            }
        }
        else socket.Enqueue(FullFrame(At,leg.Key,101,320,20), true, () => clock.Now = t);
        var task = stream.ConsumeAsync("test-only", _ => { }, stop.Token);
        await Task.Delay(1500, stop.Token);
        var quiet = cache.QuietUpstox(new("sensex",leg.Label,leg), t);
        await stop.CancelAsync();
        try { await task; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.Equal(priceFresh, quotes.Read(request,t,At) != null);
        var methods = socket.Sent.Select(x => JsonSerializer.Deserialize<JsonElement>(x.Bytes))
            .Where(m => m.GetProperty("data").GetProperty("instrumentKeys").EnumerateArray()
                .Any(k => k.GetString() == leg.Key))
            .Select(m => m.GetProperty("method").GetString() ?? "").ToArray();
        if (bookActive)
        {
            Assert.Equal(["sub"],methods);
            Assert.True(quiet);
        }
        else if (!priceFresh) Assert.Equal(["sub","unsub","sub"],methods);
        else if (seconds >= 30) Assert.Equal(["sub","change_mode"],methods);
        else Assert.Equal(["sub"],methods);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public void SameOptionRenewalPreservesTheClosedWindowButInvalidatesTheInterruptedMinute()
    {
        var s = new OptionSession();
        var leg = s.Legs.First(l => l.Strike == 84500);
        s.Cache.RenewLeg(leg, OptionEnd);
        s.Cache.StartLeg(leg);
        Assert.NotNull(s.Cache.AtClose("sensex", OptionEnd));
        s.Time.Now = OptionEnd.AddMinutes(1);
        var spotAt = s.Time.Now.AddSeconds(-1);
        s.Cache.SensexSpot(new("sensex",84500,"Upstox stream",spotAt,spotAt));
        foreach (var active in s.Legs)
        {
            var price = active.IsPut ? 99 : 101;
            for (var i = 0; i < 60; i++)
            {
                var t = OptionEnd.AddSeconds(i);
                s.Cache.Observe("sensex",active.Label,"Upstox",t,t,price,(800+i)*20,20,t,99,101,
                    option:active,bidSize:10,askSize:10);
            }
        }
        Assert.Null(s.Cache.Decision("sensex",s.Time.Now,out var check).Selected);
        Assert.Equal("DepthRenewal",check?.Cause);
        Assert.Equal(leg.Label,check?.Leg);
    }

    [Fact]
    public async Task HeldOptionUpgradesAndReturnsToLtpcWithoutUnsubscribeOrStaleMarks()
    {
        var sub = new SensexSubscriptions();
        var clock = new Clock();
        var leaders = new PeerTurnVolumeCache(clock);
        var cache = new WorkspaceFuturesPressureCache(clock, leaders);
        var socket = new Socket();
        var factory = new Sockets(socket);
        var quotes = new WorkspaceOptionStreamCache();
        var leg = sub.SensexOptions!.Around(84500).First(l => l.Strike == 84500);
        var request = new GrowwQuoteRequest("BSE", "FNO", "SENSEX84500CE");
        quotes.SetActive("sensex", [(leg.Key, request)]);
        var stream = new UpstoxIndexStreamTransport(new Clients(new Api()), factory, clock,
            quotes, sub, cache, leaders);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var key = UpstoxIndexStreamCodec.Markets.Single(p => p.Value == "sensex").Key;
        socket.Enqueue(Frame(At, [(key, 84500, At.ToUnixTimeMilliseconds())]), true);
        var task = stream.ConsumeAsync("test-only", _ => { }, stop.Token);
        try
        {
            await Task.Delay(1400, stop.Token);
            var t = At.AddSeconds(1);
            socket.Enqueue(FullFrame(t,leg.Key,101,320,20), true, () => clock.Now = t);
            socket.Enqueue(Frame(t, [(key, 84800, t.ToUnixTimeMilliseconds())]), true);
            await Task.Delay(1400, stop.Token);
            Assert.Equal(101m, quotes.Read(request, t, t)?.Price);
        }
        finally
        {
            await stop.CancelAsync();
            try { await task; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var messages = socket.Sent.Select(x => JsonSerializer.Deserialize<JsonElement>(x.Bytes))
            .Where(m => m.GetProperty("data").GetProperty("instrumentKeys").EnumerateArray()
                .Any(k => k.GetString() == leg.Key))
            .Select(m => m.GetProperty("method").GetString() + ":" + m.GetProperty("data").GetProperty("mode").GetString());
        Assert.Equal(["sub:ltpc","change_mode:full","change_mode:ltpc"],messages);
        Assert.Equal(1, factory.Calls);
        Assert.Null(cache.SubscriptionAtm(clock.Now));
    }

    [Theory]
    [InlineData("sensex", "Groww", 12000, 12000, "HistoryReadyWithinDeadline")]
    [InlineData("sensex", "Groww", 12001, 13000, "FuturesHistoryPendingAtDeadline")]
    [InlineData("nifty", "Upstox", 5900, 13000, "ImportPendingAtDeadline")]
    [InlineData("sensex", "Upstox", 8000, 9000, "HistoryReadyWithinDeadline")]
    public void LateScanSeparatesProviderFromImportAndPreservesRetry(
        string market, string provider, int arrival, int saved, string expected)
    {
        var clock = new Clock { Now = At.AddSeconds(1) };
        var times = new NativeMinuteTimings(clock);
        times.Begin(market,provider,clock.Now);
        times.Requested(market,provider,clock.Now);
        times.Record(market,provider,clock.Now,false,false);
        times.Record(market,provider,clock.Now,false,true,current:false);
        var first = times.Read(market,provider,At);
        Assert.Equal("LatestFuturesBarMissing", first?.Stage);
        clock.Now = At.AddSeconds(5);
        times.Begin(market,provider,clock.Now);
        times.Requested(market,provider,clock.Now);
        if (provider == "Upstox") times.Record(market,provider,clock.Now,true,false);
        clock.Now = At.AddMilliseconds(arrival);
        times.Record(market,provider,clock.Now,false,false);
        clock.Now = At.AddMilliseconds(saved);
        times.Record(market,provider,clock.Now,false,true,current:true);
        if (provider == "Upstox") times.Record(market,provider,clock.Now,true,true,current:true);
        var trace = times.Read(market,provider,At);
        Assert.NotNull(trace);
        Assert.Equal(first?.First,trace.First);
        Assert.Equal(expected,trace.Stage);
        Assert.Null(times.Read(market,provider,At.AddMinutes(1)));
        Assert.Null(times.Read(market == "sensex" ? "nifty" : "sensex",provider,At));
        Assert.Null(times.Read(market,provider == "Groww" ? "Upstox" : "Groww", At));
        var scan = new PressureObservation(market,Guid.NewGuid(),At,At.AddSeconds(15),84500,
            null,null,new("Unrated","InsufficientPressure",null)) { MinuteArrival = trace };
        var summary = DailyPressureReviewReader.Summarize(market, [scan], [scan], [], []);
        var report = Assert.Single(summary.FeedDetails, d => d.Provider == "Late scan · " + provider);
        Assert.Equal(expected,report.State);
        Assert.Contains("first request 1000 · retry 5000", report.LastDetail);
        Assert.Contains("first outcome LatestFuturesBarMissing", report.LastDetail);
        Assert.Contains("scan 15000", report.LastDetail);
        Assert.Equal(0,summary.RatedScans);
    }

    [Theory]
    [InlineData("nifty","Upstox","Groww")]
    [InlineData("sensex","Groww","Upstox")]
    public void LateRouteChangeIsNotReportedAsTheWorkerSleeping(string market,string active,string earlier)
    {
        var clock = new Clock { Now = At.AddMilliseconds(1408) };
        var times = new NativeMinuteTimings(clock);
        times.Begin(market,earlier,clock.Now);
        times.Requested(market,earlier,clock.Now);
        times.Record(market,earlier,clock.Now,false,false,mismatch:true);
        clock.Now = At.AddMilliseconds(22408);
        times.Begin(market,active,clock.Now);
        var trace = times.Read(market,active,At);
        Assert.NotNull(trace);
        Assert.Equal("LateProviderSwitch", trace.Stage);
        var scan = new PressureObservation(market,Guid.NewGuid(),At,At.AddSeconds(23),100,
            null,null,new("Unrated","InsufficientPressure",null)) { MinuteArrival = trace };
        var report = DailyPressureReviewReader.Summarize(market,[scan],[],[],[]);
        var row = Assert.Single(report.FeedDetails,d => d.Provider == "Late scan · " + active);
        Assert.Contains(earlier + " began 1408, ProviderChanged",row.LastDetail);
        times.Begin(market,earlier,clock.Now);
        Assert.Equal("ProviderChanged",times.Read(market,earlier,At)?.Stage);
        clock.Now = clock.Now.AddMinutes(1);
        times.Begin(market,active,clock.Now);
        var next = times.Read(market,active,At.AddMinutes(1));
        Assert.Equal("LateWorkerStart",next?.Stage);
        Assert.Null(next?.OtherProvider);
    }

    [Theory]
    [InlineData("nifty", "InstrumentLookupTimeout")]
    [InlineData("sensex", "MissingFuturesInstrument")]
    [InlineData("nifty", "FuturesHistoryFailed")]
    public void EarlyFailureAndMissingEvidenceAreNotReportedAsBrokerLatency(string market, string failure)
    {
        var clock = new Clock { Now = At.AddSeconds(1) };
        var times = new NativeMinuteTimings(clock);
        times.Begin(market, "Groww", clock.Now);
        if (failure == "FuturesHistoryFailed") times.Requested(market, "Groww", clock.Now);
        clock.Now = At.AddSeconds(3);
        times.Failed(market, "Groww", clock.Now, failure);
        times.Failed(market, "Groww", clock.Now, "HistoryImportFailed");
        var first = times.Read(market, "Groww", At)!;
        Assert.Equal(failure, first.Stage);
        if (failure != "FuturesHistoryFailed") Assert.Null(first.First.RequestedMs);
        clock.Now = At.AddSeconds(6);
        times.Begin(market, "Groww", clock.Now);
        times.Requested(market, "Groww", clock.Now);
        times.Record(market, "Groww", clock.Now, false, false);
        times.Record(market, "Groww", clock.Now, false, true, current: true);
        var trace = times.Read(market, "Groww", At)!;
        Assert.Equal("HistoryReadyWithinDeadline", trace.Stage);
        var scan = new PressureObservation(market, Guid.NewGuid(), At, At.AddSeconds(13), 100,
            null, null, new("Unrated", "InsufficientPressure", null)) { MinuteArrival = trace };
        var missing = scan with { EndUtc = At.AddMinutes(1), SeenUtc = At.AddSeconds(75) };
        var report = DailyPressureReviewReader.Summarize(market, [scan, missing], [], [], []);
        var ready = Assert.Single(report.FeedDetails, d => d.Provider == "Late scan · Groww");
        Assert.Contains("first outcome " + failure + " at 3000", ready.LastDetail);
        Assert.Equal(1, Assert.Single(report.FeedDetails, d => d.State == "TimingUnavailable").Count);
    }

    [Fact]
    public void ChainOnlyUsesUnambiguousMatchedPairsOnNearestLiveExpiry()
    {
        var sub = new SensexSubscriptions();
        var contracts = sub.SensexOptions!.Around(84500).ToArray();
        Assert.Equal(10, contracts.Length);
        Assert.All(contracts, l => Assert.Equal(new DateOnly(2026, 12, 11), l.Expiry));
        var master = OptionMaster().ToList();
        master.Add(master.Last(j => j.GetProperty("strike_price").GetInt32() == 84500));
        var chain = SensexPressureChain.FromCatalog(new(2026,12,7), master)!;
        Assert.Equal(8, chain.Around(84500).Count());
        Assert.DoesNotContain(chain.Around(84500), l => l.Strike == 84500);
        Assert.Null(SensexPressureChain.FromCatalog(new(2026,12,19), master));
        Assert.Equal(84600, SensexPressureChain.Atm(84550));
    }
}
