using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class SensexVolumeReviewTests
{
    private static readonly DateTimeOffset End = new(2026,12,30,7,9,0,TimeSpan.Zero);
    private const string Symbol = "SENSEX26DECFUT";
    private static readonly GrowwHistoricalCandle Prior = new("2026-12-30T12:37:00",82003.3m,82003.3m,82003.3m,82003.3m,20,null);
    private static readonly GrowwHistoricalCandle Current = Prior with { SourceTimestamp = "2026-12-30T12:38:00" };
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = End.AddMilliseconds(510);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("published", "ClosedQuote", 1)]
    [InlineData("primary-ready", null, 0)]
    [InlineData("route-changed", null, 0)]
    [InlineData("overslept", null, 0)]
    [InlineData("stream-ready", "Stream", 0)]
    public async Task StandbyRechecksOwnershipTimeAndStreamBeforeUsingItsOnlyQuote(
        string scenario, string? expectedProof, int calls)
    {
        var clock = new Clock { Now = End.AddMilliseconds(384) };
        var cache = new SensexMinuteCache(clock);
        cache.Reset(Symbol);
        var input = new GrowwHistoricalCandles([Prior], null, 1) { Source = "Upstox" };
        int count = 0;
        bool StillNeeded()
        {
            if (scenario == "stream-ready")
            {
                foreach (var open in new[] { End.AddMinutes(-2), End.AddMinutes(-1) })
                    foreach (var ms in new[] { 400, 510 })
                    {
                        clock.Now = open.AddMinutes(1).AddMilliseconds(ms);
                        cache.ObserveClosedFuture(Symbol, open, clock.Now, Prior.Open, Prior.High, Prior.Low, Prior.Close, 20);
                    }
            }
            clock.Now = End.AddMilliseconds(scenario == "overslept" ? 765 : 560);
            return scenario is not ("primary-ready" or "route-changed");
        }
        Task<GrowwHistoricalCandle?> Read(CancellationToken token)
        {
            count++;
            return Task.FromResult<GrowwHistoricalCandle?>(clock.Now >= End.AddMilliseconds(550) ? Current : null);
        }
        var (rows, proof) = await GrowwSensexFuturesMarketDataService.SupplementStandbyAsync(
            input, cache, Symbol, End, clock, true, Read, CancellationToken.None, StillNeeded);
        Assert.Equal(calls, count);
        Assert.Equal(expectedProof, proof);
        if (expectedProof == null) Assert.Same(input, rows);
        else Assert.Equal(Current, rows.Candles[^1]);
    }

    [Fact]
    public async Task CancellingBeforeStandbyQuoteDoesNotStartAnHttpRead()
    {
        using var stop = new CancellationTokenSource();
        var clock = new Clock { Now = End.AddMilliseconds(350) };
        var pending = GrowwSensexFuturesMarketDataService.SupplementStandbyAsync(
            new GrowwHistoricalCandles([Prior], null, 1) { Source = "Upstox" },
            new SensexMinuteCache(clock), Symbol, End, clock, true,
            _ => throw new InvalidOperationException(), stop.Token, () => true);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void Actual1239CloseIsZeroNotTheFollowingTwentyUnits()
    {
        using var response = JsonDocument.Parse("""
            {"status":"success","data":{"candles":[
              ["2026-12-30T12:39:00+05:30",82027.35,82027.35,82027.35,82027.35,20],
              ["2026-12-30T12:38:00+05:30",82003.3,82003.3,82003.3,82003.3,0],
              ["2026-12-30T12:37:00+05:30",82003.3,82003.3,82003.3,82003.3,20]]}}
            """);
        var rows = UpstoxHistoricalCandleBackup.Parse(response.RootElement, new(2026,12,30)) with { Source = "Upstox" };
        var review = new SensexVolumeReview();
        var contract = Guid.NewGuid();
        review.Roll(End, new(contract, Symbol, End));
        review.Observe(contract, "Upstox", End.AddMinutes(1), rows);
        Assert.Equal("Zero", review.Roll(End.AddMinutes(1), null)?.Status);
        Assert.Equal("NoPositiveVolume", GrowwSensexFuturesMarketDataService.CheckSensexStandby(rows, "Upstox", End));
        var valid = NiftyClosedMinuteRefresh.PublishedFutures(rows);
        Assert.Equal(2, valid.Candles.Count);
        Assert.Equal("BarAbsent", GrowwSensexFuturesMarketDataService.CheckSensexStandby(valid, "Upstox", End));
        Assert.Equal("Confirmed", GrowwSensexFuturesMarketDataService.CheckSensexStandby(valid, "Upstox", End.AddMinutes(1)));
    }

    [Theory]
    [InlineData("missing", "Unresolved")]
    [InlineData("wrong-contract", "Unresolved")]
    [InlineData("wrong-provider", "Unresolved")]
    [InlineData("duplicate-conflict", "Unresolved")]
    [InlineData("different", "Disagreement")]
    [InlineData("delayed", "Positive")]
    [InlineData("corrected", "Positive")]
    public void NextHistoryOnlyDescribesTheExactMiss(string scenario, string expected)
    {
        var review = new SensexVolumeReview();
        var id = Guid.NewGuid();
        var next = End.AddMinutes(1);
        review.Roll(End, new(id, Symbol, End));
        var zero = Current with { Volume = 0 };
        GrowwHistoricalCandles rows = new(scenario switch
        {
            "missing" => [Prior],
            "duplicate-conflict" => [Current, zero],
            _ => [Current]
        }, null, 1);
        if (scenario is "different" or "corrected")
            review.Observe(id, "Groww", next, new([zero], null, 1));
        if (scenario == "different") rows = rows with { Source = "Upstox" };
        review.Observe(scenario == "wrong-contract" ? Guid.NewGuid() : id,
            scenario == "wrong-provider" ? "Upstox" : rows.Source, next, rows);
        Assert.Equal(expected, review.Roll(next, null)?.Status);
        Assert.Null(review.Roll(next, null));
    }

    [Theory]
    [InlineData("valid", true, 1)]
    [InlineData("stream", true, 0)]
    [InlineData("zero", false, 1)]
    [InlineData("stale", false, 1)]
    [InlineData("timeout", false, 1)]
    [InlineData("too-late", false, 1)]
    [InlineData("retry", false, 0)]
    [InlineData("groww", false, 0)]
    [InlineData("no-baseline", false, 0)]
    [InlineData("published-zero", false, 0)]
    [InlineData("conflict", false, 0)]
    public async Task OnlyVerifiedSameSourceEvidenceCanSupplementStandby(string scenario, bool recovered, int calls)
    {
        var clock = new Clock();
        var cache = new SensexMinuteCache(clock);
        if (scenario == "stream")
        {
            cache.Reset(Symbol);
            foreach (var open in new[] { End.AddMinutes(-2), End.AddMinutes(-1) })
                foreach (var ms in new[] { 100, 200 })
                {
                    clock.Now = open.AddMinutes(1).AddMilliseconds(ms);
                    cache.ObserveClosedFuture(Symbol, open, clock.Now, Prior.Open, Prior.High, Prior.Low, Prior.Close, 20);
                }
        }
        var input = new GrowwHistoricalCandles(scenario switch
        {
            "no-baseline" => [],
            "published-zero" => [Prior, Current with { Volume = 0 }],
            "conflict" => [Prior, Current, Current with { Volume = 40 }],
            _ => [Prior]
        }, null, 1) { Source = scenario == "groww" ? "Groww" : "Upstox" };
        int count = 0;
        Task<GrowwHistoricalCandle?> Quote(CancellationToken ct)
        {
            count++;
            if (scenario == "timeout") throw new TimeoutException();
            if (scenario == "too-late") clock.Now = End.AddSeconds(1);
            return Task.FromResult<GrowwHistoricalCandle?>(scenario switch
            {
                "zero" => Current with { Volume = 0 },
                "stale" => Prior,
                _ => Current
            });
        }
        var (rows, proof) = await GrowwSensexFuturesMarketDataService.SupplementStandbyAsync(
            input, cache, Symbol, End, clock, scenario != "retry", Quote, CancellationToken.None);
        Assert.Equal(calls, count);
        if (!recovered)
        {
            Assert.Same(input, rows);
            return;
        }
        Assert.Equal(scenario == "stream" ? "Stream" : "ClosedQuote", proof);
        Assert.Equal("Confirmed", GrowwSensexFuturesMarketDataService.CheckSensexStandby(rows, "Upstox", End));
        Assert.Equal(Current, rows.Candles[^1]);
    }
}
