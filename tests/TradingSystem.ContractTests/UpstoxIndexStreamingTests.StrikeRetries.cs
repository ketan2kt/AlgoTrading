using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Infrastructure.MarketData;
using Binding = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.Binding;
using TradeStamp = TradingSystem.Infrastructure.MarketData.SensexContinuationFeed.TradeStamp;

namespace TradingSystem.ContractTests;

public sealed partial class UpstoxIndexStreamingTests
{
    [Theory]
    [InlineData(82400, "late")]
    [InlineData(-82400, "late")]
    [InlineData(82400, "different")]
    [InlineData(-82400, "reconnect")]
    [InlineData(82400, "reserved")]
    [InlineData(-82400, "missing")]
    [InlineData(82400, "expired")]
    public void DisputedComparisonCanUseOneUnspentHistoryReadAfterScoring(int strike, string mode)
    {
        var clock = new Clock { Now = At.AddMilliseconds(55) };
        var source = new RetryStrip
        {
            StampEpoch = At.AddSeconds(-1).ToUnixTimeMilliseconds(),
            CanStamp = (b,_) => b.SignedStrike == strike,
            Read = (_,_) => new Premium(662,664,652,655.85m,920,0)
        };
        var feed = new SensexContinuationFeed(clock,source);
        var b = Strike(strike);
        var other = Strike(-strike);
        feed.Track([b,other]);
        using var stop = new CancellationTokenSource();
        var traded = At.AddMilliseconds(-944);
        feed.Print(b.Key,traded,clock.Now,Book(traded,657));
        feed.CheckQuietStrikes(At,stop.Token);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open,16)!;
        Assert.Equal("Conflict:Missing", feed.Repairs(At)![strike]);
        if (mode == "reserved") feed.RequestBatch(At,panel,[-strike],stop.Token);
        if (mode == "reconnect") feed.Disconnect();
        clock.Now = mode == "expired" ? At.AddSeconds(1) : At.AddMilliseconds(752);
        if (mode != "missing") source.Final = new("2026-12-07T11:29:00",661,664,652,657,930,null);
        HashSet<int> keys = [mode == "different" ? -strike : strike];
        feed.DeferComparison(At,panel,keys,stop.Token);
        feed.DeferComparison(At,panel,keys,stop.Token);
        Assert.Equal(mode is "late" or "missing" ? 2 : 1, source.Finals.Count);
        Assert.Equal(mode == "late" ? 657 : 0, feed.Snapshot(open,16)!.Prices[strike][^1].Close);
        Assert.False(feed.Snapshot(open,16)!.Prices[-strike][^1].Valid);
        stop.Cancel();
    }

    [Theory]
    [InlineData(82300,"match")]
    [InlineData(-82300,"match")]
    [InlineData(82300,"differentPrice")]
    [InlineData(-82300,"differentVolume")]
    [InlineData(82300,"differentTime")]
    [InlineData(-82300,"reconnect")]
    [InlineData(82300,"before")]
    [InlineData(-82300,"future")]
    [InlineData(-82300,"newer")]
    [InlineData(82300,"native")]
    [InlineData(-82300,"late")]
    public void LiveBoundaryStampRequiresExactSameNativeTrade(int strike, string scenario)
    {
        var clock = new Clock { Now = At.AddMilliseconds(80) };
        var feed = new SensexContinuationFeed(clock);
        var b = Strike(strike);
        feed.Track([b]);
        var trade = At.AddMilliseconds(-314);
        var stamp = new TradeStamp(trade.ToUnixTimeMilliseconds(), 657, 1930);
        feed.Bar(b.Key, At.AddMinutes(-1), trade, new(661,664,652,657,930,18), stamp);
        if (scenario == "newer") feed.Print(b.Key, At.AddMilliseconds(-1), clock.Now, Book(At.AddMilliseconds(-1),658));
        if (scenario == "native") feed.Bar(b.Key, At.AddMinutes(-1), At, new(661,664,652,658,950,20));
        if (scenario == "reconnect") feed.Disconnect();
        if (scenario == "late") clock.Now = At.AddSeconds(1);
        var publication = scenario == "before" ? trade : scenario == "future" ? clock.Now.AddMilliseconds(1) : clock.Now;
        feed.ConfirmPublishedStamp(b.Key, publication, scenario switch
        {
            "differentPrice" => stamp with { Price = 656 },
            "differentVolume" => stamp with { Total = 1950 },
            "differentTime" => stamp with { Epoch = stamp.Epoch + 1 },
            _ => stamp
        });
        var result = feed.Snapshot(At.AddMinutes(-16),16)!.Prices[strike][^1];
        Assert.Equal(scenario == "match" ? 657 : scenario == "native" ? 658 : 0, result.Close);
        if (scenario == "match") Assert.Equal(18, result.Oi);
    }

    [Theory]
    [InlineData(82300,1017)]
    [InlineData(82200,1013)]
    [InlineData(82100,720)]
    [InlineData(82300,720)]
    [InlineData(-82000,721)]
    [InlineData(82300,721)]
    [InlineData(82300,753)]
    [InlineData(82500,715)]
    [InlineData(82400,722)]
    public void LateComparisonRequiresExactFinalAndSameSubscription(int strike, int elapsed)
    {
        var clock = new Clock { Now = At.AddMilliseconds(elapsed) };
        using var stop = new CancellationTokenSource();
        var source = new RetryStrip { CanStamp = (_,_) => false, Read = (_,_) => null };
        var feed = new SensexContinuationFeed(clock, source);
        var b = Strike(strike);
        var opposite = Strike(-strike);
        feed.Track([b, opposite]);
        var panel = feed.Snapshot(At.AddMinutes(-16),16)!;
        HashSet<int> missing = [strike];
        Assert.True(feed.DeferComparison(At, panel, missing, stop.Token));
        Assert.Empty(feed.BatchReport(At)!.Pending);
        var final = new Premium(661,664,652,657,930,0);
        feed.Bar(opposite.Key, At.AddMinutes(-1), At, final);
        feed.Bar(b.Key, At.AddMinutes(-1), At.AddMilliseconds(-1), final);
        Assert.False(feed.ComparisonReady(At, panel, missing));
        clock.Now = At.AddMilliseconds(1320);
        feed.Bar(b.Key, At.AddMinutes(-1), clock.Now, final);
        Assert.True(feed.ComparisonReady(At, panel, missing));
        Assert.Equal(657, feed.Snapshot(At.AddMinutes(-16),16)!.Prices[strike][^1].Close);
        clock.Now = At.AddSeconds(4);
        Assert.False(feed.ComparisonReady(At, panel, missing));
        Assert.False(feed.DeferComparison(At, panel, missing, stop.Token));
        clock.Now = At.AddSeconds(2);
        feed.Track([opposite]);
        feed.Track([opposite,b]);
        feed.Bar(b.Key,At.AddMinutes(-1),clock.Now,final);
        Assert.False(feed.ComparisonReady(At, panel, missing));
        Assert.False(feed.DeferComparison(At, panel, missing, stop.Token));
        stop.Cancel();
    }

    [Theory]
    [InlineData(82800,82400)]
    [InlineData(-82200,-82400)]
    [InlineData(82200,82000)]
    public async Task MultipleConflictsReserveTheFinalForTheActualComparison(int needed, int other)
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var source = new RetryStrip
        {
            CanStamp = (_,_) => true,
            Read = (_,_) => new Premium(662,664,652,655.85m,920,0),
            Final = new("2026-12-07T11:29:00",661,664,652,657,930,null)
        };
        var feed = new SensexContinuationFeed(clock,source);
        var keys = new[] { Strike(other), Strike(needed) };
        feed.Track(keys);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var trade = At.AddMilliseconds(-200);
        foreach (var b in keys) feed.Print(b.Key,trade,clock.Now,Book(trade,657));
        feed.CheckQuietStrikes(At,stop.Token);
        Assert.Empty(source.Finals);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open,16)!;
        clock.Now = At.AddMilliseconds(220);
        var missing = new HashSet<int> { needed };
        Assert.True(feed.RequestComparisons(At,panel,missing,stop.Token));
        var result = await feed.NextClosedPanelAsync(panel,open,16,missing,stop.Token,comparisonOnly:true);
        Assert.NotNull(result);
        Assert.Equal(657,result.Prices[needed][^1].Close);
        Assert.False(result.Prices[other][^1].Valid);
        Assert.Equal(needed,Assert.Single(source.Finals));
        Assert.Empty(feed.BatchReport(At)!.Pending);
    }

    [Theory]
    [InlineData(-82200)]
    [InlineData(82400)]
    public async Task PrimedStripCatchesUpBeforeDelayedScorerAndReservesFinalRetry(int strike)
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var premium = new Premium(662,664,652,655.85m,920,0);
        var source = new RetryStrip
        {
            CanStamp = (_,_) => true,
            Read = (b,n) => b.SignedStrike == strike && n < 3 ? null : premium
        };
        var feed = new SensexContinuationFeed(clock, source);
        feed.Track([Strike(strike), Strike(-strike)]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        feed.Prime(At, stop.Token);
        feed.CheckQuietStrikes(At, stop.Token);
        foreach (var ms in new[] { 300, 450, 550 })
        {
            clock.Now = At.AddMilliseconds(ms);
            feed.CheckQuietStrikes(At, stop.Token, retry: true);
        }
        Assert.Equal(2, source.Requests.Count);
        Assert.Equal([strike], source.Requests[1]);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open, 16)!;
        Assert.True(feed.RequestComparisons(At, panel, new HashSet<int> { strike }, stop.Token));
        Assert.Equal(3, source.Requests.Count);
        Assert.Equal(premium, feed.Snapshot(open,16)!.Prices[strike][^1]);
        await stop.CancelAsync();
    }

    [Theory]
    [InlineData(82200)]
    [InlineData(-82100)]
    public async Task ComparisonRetryCannotMixAReconnectedStripWithItsPreviousPanel(int strike)
    {
        var clock = new Clock { Now = At.AddMilliseconds(210) };
        var source = new RetryStrip { CanStamp = (_,_) => false, Read = (_,_) => null };
        var feed = new SensexContinuationFeed(clock, source);
        feed.Track([Strike(strike), Strike(-strike)]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open, 16)!;
        var missing = new HashSet<int> { strike };
        Assert.True(feed.RequestComparisons(At, panel, missing, stop.Token));
        var waiting = feed.NextClosedPanelAsync(panel, open, 16, missing, stop.Token, comparisonOnly: true);
        feed.Disconnect();
        Assert.Null(await waiting.WaitAsync(stop.Token));
        Assert.False(feed.RequestComparisons(At, panel, missing, stop.Token));
        Assert.Empty(feed.BatchReport(At)!.Pending);
        await stop.CancelAsync();
    }

    [Theory]
    [InlineData(82200, 194)]
    [InlineData(-82100, 318)]
    [InlineData(82500, 698)]
    public async Task ComparisonGapRecoversWithoutStartingMinuteLongRetries(int strike, int after)
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var premium = new Premium(662,664,652,655.85m,920,0);
        var source = new RetryStrip
        {
            CanStamp = (_,_) => true,
            Read = (b,n) => b.SignedStrike == strike && n == 1 ? null : premium
        };
        var feed = new SensexContinuationFeed(clock, source);
        feed.Track([Strike(strike), Strike(-strike)]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        feed.Prime(At, stop.Token);
        feed.CheckQuietStrikes(At, stop.Token);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open,16)!;
        var chain = new SensexContinuationFeed.ObservedChain(panel);
        Assert.False(chain[strike][^1].Valid);
        Assert.True(chain[-strike][^1].Valid);
        clock.Now = At.AddMilliseconds(after);
        Assert.True(feed.RequestComparisons(At, panel, chain.Missing, stop.Token));
        var waiting = feed.NextClosedPanelAsync(panel, open, 16, chain.Missing, stop.Token, comparisonOnly: true);
        if (after < 260)
        {
            clock.Now = At.AddMilliseconds(300);
            feed.CheckQuietStrikes(At, stop.Token, retry: true);
        }
        var updated = await waiting.WaitAsync(stop.Token);
        Assert.NotNull(updated);
        Assert.Equal(premium, updated.Prices[strike][^1]);
        Assert.Equal([strike], source.Requests[1]);
        Assert.Empty(feed.BatchReport(At)!.Pending);
        clock.Now = At.AddMilliseconds(720);
        Assert.False(feed.RequestComparisons(At, panel, chain.Missing, stop.Token));
        Assert.Null(await feed.NextClosedPanelAsync(panel, open, 16, chain.Missing, stop.Token, comparisonOnly: true));
        Assert.NotNull(await feed.NextClosedPanelAsync(panel, open, 16, chain.Missing, stop.Token));
        await stop.CancelAsync();
    }

    [Theory]
    [InlineData(-82000, true)]
    [InlineData(82400, true)]
    [InlineData(-82000, false)]
    [InlineData(82400, false)]
    public async Task DisputedComparisonUsesOnlyTheExactPublishedCloseAndReservesBothRequiredReads(int strike, bool published)
    {
        var clock = new Clock { Now = At.AddMilliseconds(55) };
        var b = Strike(strike);
        var source = new RetryStrip
        {
            CanStamp = (k,_) => k.SignedStrike == strike,
            Read = (_,_) => new Premium(662,664,652,655.85m,920,0),
            Final = new(published ? "2026-12-07T11:29:00" : "2026-12-07T11:30:00", 661,664,652,657,930,null)
        };
        var feed = new SensexContinuationFeed(clock, source);
        feed.Track([b, Strike(82200), Strike(-82200)]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var trade = At.AddMilliseconds(-230);
        feed.Print(b.Key,trade,clock.Now,Book(trade,657m));
        feed.CheckQuietStrikes(At,stop.Token);
        Assert.Equal(1,source.FinalReadsAtFirstUnrolled);
        Assert.Equal(published ? 657m : 0m,feed.Snapshot(At.AddMinutes(-16),16)!.Prices[strike][^1].Close);
        feed.RequestBatch(At,null,[strike],stop.Token);
        clock.Now = At.AddMilliseconds(350);
        feed.CheckQuietStrikes(At,stop.Token,retry:true);
        Assert.Equal(strike, Assert.Single(source.Finals));
        Assert.Equal(published ? "Conflict:Recovered" : "Conflict:Missing",feed.Repairs(At)![strike]);
        foreach (var required in new[] { 82200, -82200 })
        {
            await feed.RepairAsync(At,required,null,source.ReadOptionCloseAsync,stop.Token);
            Assert.Contains(required, source.Finals);
        }
        await stop.CancelAsync();
    }

    private sealed class RetryStrip : ISensexOptionSnapshots, ISensexVolumeCheck, ISensexUnrolledCheck, ISensexConflictClose
    {
        internal TaskCompletionSource<Dictionary<string, TradeStamp>>? DelayedFirst;
        internal GrowwHistoricalCandle? Final;
        internal int? FinalReadsAtFirstUnrolled;
        internal List<int> Finals { get; } = [];
        public Task<GrowwHistoricalCandle?> ReadOptionCloseAsync(Binding binding, DateTimeOffset end, CancellationToken token)
        {
            Finals.Add(binding.SignedStrike);
            return Task.FromResult(Final);
        }
        internal List<int[]> Requests { get; } = [];
        internal long? StampEpoch { get; init; }
        internal required Func<Binding, int, bool> CanStamp;
        internal required Func<Binding, int, Premium?> Read;
        public Task<Dictionary<string, TradeStamp>> ReadStampsAsync(Binding[] keys, DateTimeOffset end,
            CancellationToken token)
        {
            Requests.Add(keys.Select(b => b.SignedStrike).ToArray());
            if (Requests.Count == 1 && DelayedFirst != null) return DelayedFirst.Task;
            return Task.FromResult(keys.Where(b => CanStamp(b,Requests.Count)).ToDictionary(b => b.Key,
                _ => new TradeStamp(StampEpoch ?? end.AddMilliseconds(-500 + Requests.Count).ToUnixTimeMilliseconds(),655.85m,9400)));
        }

        public Task<Dictionary<string, Premium>> ReadUnrolledAsync(Binding[] keys, DateTimeOffset end,
            IReadOnlyDictionary<string, TradeStamp> first, Action<IReadOnlyDictionary<string, Premium>> onFinals,
            CancellationToken token)
        {
            FinalReadsAtFirstUnrolled ??= Finals.Count;
            var rows = new Dictionary<string,Premium>();
            foreach (var b in keys)
                if (Read(b,Requests.Count) is { } candle) rows.Add(b.Key,candle);
            return Task.FromResult(rows);
        }

        public async Task<Dictionary<string, Premium>> ClosesAsync(Binding[] keys, DateTimeOffset end,
            CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite,token);
            return [];
        }
        public Task<GrowwQuote?> TradeAsync(Binding binding, CancellationToken token) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(82300,false)]
    [InlineData(-82500,false)]
    [InlineData(82800,true)]
    [InlineData(-82200,true)]
    public async Task SlowStripDoesNotBlockIndependentStrikeProof(int strike, bool comparison)
    {
        var clock = new Clock { Now = At.AddMilliseconds(52) };
        var source = new RetryStrip
        {
            DelayedFirst = new(),
            CanStamp = (_,_) => true,
            Read = (_,_) => new Premium(662,664,652,655.85m,920,0)
        };
        var feed = new SensexContinuationFeed(clock,source);
        var keys = new[] { Strike(strike), Strike(-strike) };
        feed.Track(keys);
        var open = At.AddMinutes(-16);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        feed.Prime(At,stop.Token);
        feed.CheckQuietStrikes(At,stop.Token);
        clock.Now = At.AddMilliseconds(300);
        feed.CheckQuietStrikes(At,stop.Token,retry:true);
        Assert.Single(source.Requests);
        var panel = feed.Snapshot(open,16)!;
        var wanted = new HashSet<int> { strike };
        if (comparison) Assert.True(feed.RequestComparisons(At,panel,wanted,stop.Token));
        else feed.RequestBatch(At,panel,wanted,stop.Token);
        feed.CheckQuietStrikes(At,stop.Token,retry:true);
        var result = await feed.NextClosedPanelAsync(panel,open,16,wanted,stop.Token,comparison);
        Assert.Equal(655.85m,result!.Prices[strike][^1].Close);
        Assert.False(result.Prices[-strike][^1].Valid);
        Assert.Equal([strike],source.Requests[1]);
        Assert.False(source.DelayedFirst.Task.IsCompleted);
        source.DelayedFirst.SetResult([]);
        Assert.Equal(2,feed.BatchReport(At)!.VerifiedReads);
        await stop.CancelAsync();
    }

    // Reproduce the observed timing and strike. The intermediate responses
    // are fixtures: archived summaries did not contain per-strike timestamps.
    [Theory]
    [InlineData(82200,8744,true)]
    [InlineData(-82000,1208,false)]
    [InlineData(-82300,1220,false)]
    [InlineData(-82300,1136,true)]
    public async Task RecheckUsesOnlyTheMissingStrikeInsideTheSameSecond(int strike, int priorDelay, bool missingStamp)
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var premium = new Premium(662,664,652,655.85m,920,0);
        var source = new RetryStrip
        {
            CanStamp = (b,n) => b.SignedStrike != strike || !missingStamp || n > 1,
            Read = (b,n) => b.SignedStrike == strike && n == 1 ? null : premium
        };
        var feed = new SensexContinuationFeed(clock,source);
        feed.Track([Strike(strike),Strike(-strike)]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        feed.CheckQuietStrikes(At,stop.Token);
        var open = At.AddMinutes(-16);
        var panel = feed.Snapshot(open,16)!;
        Assert.False(panel.Prices[strike][^1].Valid);
        Assert.True(panel.Prices[-strike][^1].Valid);
        clock.Now = At.AddMilliseconds(164);
        var required = new HashSet<int> { strike };
        feed.RequestBatch(At,panel,required,stop.Token);
        var waiting = feed.NextClosedPanelAsync(panel,open,16,required,stop.Token);
        Assert.False(waiting.IsCompleted);
        clock.Now = At.AddMilliseconds(300);
        feed.CheckQuietStrikes(At,stop.Token,retry:true);
        var closed = await waiting.WaitAsync(stop.Token);
        Assert.NotNull(closed);
        Assert.Equal(premium,closed.Prices[strike][^1]);
        Assert.True(clock.Now < At.AddMilliseconds(Math.Min(1000,priorDelay)));
        clock.Now = At.AddMilliseconds(650);
        feed.CheckQuietStrikes(At,stop.Token,retry:true);
        Assert.Equal(2,source.Requests.Count);
        Assert.Equal([strike],source.Requests[1]);
        var report = feed.BatchReport(At)!;
        Assert.Empty(report.Pending);
        Assert.Contains(missingStamp ? "NoPriorStamp" : "NoMatch",report.StrikeProof![strike]);
        Assert.Contains("300:Matched",report.StrikeProof[strike]);
        await stop.CancelAsync();
    }

    [Theory]
    [InlineData(82200,true)]
    [InlineData(-82300,true)]
    [InlineData(82200,false)]
    [InlineData(-82300,false)]
    public async Task NewerTradeRequiresRevalidationAndRetryBudgetIsPerMinute(int strike, bool catchesUp)
    {
        var clock = new Clock { Now = At.AddMilliseconds(50) };
        var b = Strike(strike);
        var source = new RetryStrip
        {
            CanStamp = (_,_) => true,
            Read = (_,_) => new Premium(662,664,652,655.85m,920,0)
        };
        var feed = new SensexContinuationFeed(clock,source);
        feed.Track([b]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var trade = At.AddMilliseconds(catchesUp ? -497 : -496);
        feed.Print(b.Key,trade,clock.Now,Book(trade,655.85m));
        feed.CheckQuietStrikes(At,stop.Token);
        feed.RequestBatch(At,null,[strike],stop.Token);
        foreach (var delay in new[] { 300,300,450,650,825,920,1000 })
        {
            clock.Now = At.AddMilliseconds(delay);
            feed.CheckQuietStrikes(At,stop.Token,retry:true);
        }
        var report = feed.BatchReport(At)!;
        Assert.Equal(3,source.Requests.Count);
        Assert.Equal(3,report.VerifiedReads);
        Assert.Contains("NewerPrint",report.StrikeProof![strike]);
        Assert.Equal(catchesUp,feed.Snapshot(At.AddMinutes(-16),16)!.Prices[strike][^1].Valid);
        Assert.Equal(catchesUp,report.Pending.Length == 0);
        await stop.CancelAsync();
    }
}
