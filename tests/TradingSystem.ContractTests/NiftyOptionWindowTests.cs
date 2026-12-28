using System.Globalization;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.ContractTests;

public class NiftyOptionWindowTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 14, 14, 15, 0, TimeSpan.FromMinutes(330));
    private const string Symbol = "NSE-NIFTY-15Dec26-25500-CE";
    private static GrowwHistoricalCandles Data(string provider, int count) =>
        new(Enumerable.Range(1, count).Select(i => new GrowwHistoricalCandle(
            End.AddMinutes(-i).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            100, 110, 90, 105, 75, 400)).ToArray(), 105, 1) { Source = provider };

    [Theory]
    [InlineData("Groww", 6)]
    [InlineData("Upstox", 6)]
    [InlineData("Groww", 13)]
    [InlineData("Upstox", 13)]
    public async Task RepairsOnlyBadLegThenReusesOnlySameContract(string source, int length)
    {
        var clock = new NiftyPremiumResponseRecoveryTests.Clock();
        var window = new NiftyOptionWindow(source, End, length, clock);
        var id = Guid.NewGuid();
        int initial = 0, repairs = 0;
        var good = Data(source, length);
        var missing = good with { Candles = good.Candles.Skip(1).ToArray() };
        Task<GrowwHistoricalCandles> Read(string feed, GrowwHistoricalCandleRequest req, CancellationToken ct)
        {
            initial++;
            Assert.Equal(source, feed);
            Assert.Equal(End.AddMinutes(-length), req.StartUtc);
            Assert.Equal(End, req.EndUtc);
            return Task.FromResult(missing);
        }
        Task<GrowwHistoricalCandles> Repair(string feed, GrowwHistoricalCandleRequest req, CancellationToken ct)
        {
            repairs++;
            Assert.Equal(source, feed);
            return Task.FromResult(good);
        }
        Task<GrowwHistoricalCandles?> Get(Guid contract, string symbol) =>
            window.ReadAsync(contract, symbol, length == 13, Read, Repair, default);
        Assert.Same(good, await Get(id, Symbol));
        Assert.Same(good, await Get(id, Symbol));
        Assert.Equal(1, initial);
        Assert.Equal(1, repairs);
        Assert.Equal(1, window.Hits);
        Assert.True(window.Matches(source, End, length));
        Assert.False(window.Matches(source, End.AddMinutes(1), length));
        Assert.False(window.Matches(source, End.AddDays(1), length));
        Assert.False(window.Matches(source == "Groww" ? "Upstox" : "Groww", End, length));
        Assert.False(window.Matches(source, End, length == 6 ? 13 : 6));
        await Get(Guid.NewGuid(), Symbol);
        await Get(id, "NSE-NIFTY-22Dec26-25500-CE");
        Assert.Equal(3, initial);
        Assert.Equal(3, repairs);
    }

    [Theory]
    [InlineData("Groww", "CE", 5)]
    [InlineData("Groww", "PE", 10)]
    [InlineData("Upstox", "CE", 10)]
    [InlineData("Upstox", "PE", 5)]
    [InlineData("Groww", "CE", 10)]
    [InlineData("Groww", "PE", 5)]
    [InlineData("Upstox", "CE", 5)]
    [InlineData("Upstox", "PE", 10)]
    public async Task SparseOiGetsOneLateRepairOnlyWhileIdle(string source,string side,int lots)
    {
        foreach (var result in new[] { "complete", "wrong", "throttle", "timeout" })
        {
            var time = new NiftyPremiumResponseRecoveryTests.Clock { Now = End.AddSeconds(8) };
            var window = new NiftyOptionWindow(source, End, 13, time);
            var id = Guid.NewGuid();
            var full = Data(source,13);
            var sparse = full with { Candles = full.Candles.Select(b=>b with { OpenInterest = null, Volume = lots*65 }).ToArray() };
            var reads = 0;
            Task<GrowwHistoricalCandles> Refresh(string _, GrowwHistoricalCandleRequest request,CancellationToken ct)
            {
                if (++reads == 1) return Task.FromResult(sparse);
                return result switch
                {
                    "throttle" => throw new GrowwApiException("Test","RATE_LIMIT",429),
                    "timeout" => throw new TimeoutException(),
                    "wrong" => Task.FromResult(full with { Source = "Other" }),
                    _ => Task.FromResult(full)
                };
            }
            Task<GrowwHistoricalCandles?> Read() => window.ReadAsync(id,Symbol.Replace("CE",side),true,
                (_,_,_)=>Task.FromResult(sparse),Refresh,default);
            Assert.Same(sparse,await Read());
            Assert.True(window.CanRecover);
            Assert.Same(sparse,await Read());
            time.Now = End.AddSeconds(41);
            Assert.Same(result=="complete" ? full : sparse,await Read());
            Assert.Equal(result=="throttle",window.Throttled);
            time.Now = End.AddMinutes(1);
            Assert.Same(result=="complete" ? full : sparse,await Read());
            Assert.Equal(2,reads);
        }
    }

    [Theory]
    [InlineData(6, 320)]
    [InlineData(13, 1500)]
    public async Task StalledFirstReadLeavesRoomForRecoveryAndCannotOverwriteIt(int minutes, int limit)
    {
        var clock = new NiftyPremiumResponseRecoveryTests.Clock();
        var window = new NiftyOptionWindow("Groww", End, minutes, clock);
        var never = new TaskCompletionSource<GrowwHistoricalCandles>(TaskCreationOptions.RunContinuationsAsynchronously);
        var good = Data("Groww", minutes);
        var id = Guid.NewGuid();
        var result = window.ReadAsync(id, Symbol, minutes == 13, (_, _, _) => never.Task,
            (_, _, _) => Task.FromResult(good), default);
        clock.Advance(limit - 1);
        Assert.False(result.IsCompleted);
        clock.Advance(1);
        Assert.Same(good, await result.WaitAsync(TimeSpan.FromSeconds(5)));
        never.SetResult(Data("Groww", 1));
        Assert.Same(good, await window.ReadAsync(id, Symbol, minutes == 13, Fail, Fail, default));
    }

    private static Task<GrowwHistoricalCandles> Fail(string _, GrowwHistoricalCandleRequest request,
        CancellationToken token) => throw new Xunit.Sdk.XunitException("unexpected read");

    [Fact]
    public async Task MissingOiSnapshotIsRepairedWithoutMergingBrokers()
    {
        var clock = new NiftyPremiumResponseRecoveryTests.Clock();
        var window = new NiftyOptionWindow("Upstox", End, 13, clock);
        var good = Data("Upstox", 13);
        var gap = good with { Candles = good.Candles.Where((_, i) => i != 3).ToArray() };
        var value = await window.ReadAsync(Guid.NewGuid(), Symbol, true, (_,_,_) => Task.FromResult(gap),
            (_,_,_) => Task.FromResult(good), default);
        Assert.Same(good, value);
        var noMix = await window.ReadAsync(Guid.NewGuid(), Symbol, true, (_,_,_) => Task.FromResult(gap),
            (_,_,_) => Task.FromResult(Data("Groww", 13)), default);
        Assert.Same(gap, noMix);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(13)]
    public async Task WrongProviderMissingLatestDuplicateAndUnclosedWindowsCannotProduceInput(int minutes)
    {
        var clock = new NiftyPremiumResponseRecoveryTests.Clock();
        var window = new NiftyOptionWindow("Upstox", End, minutes, clock);
        var good = Data("Upstox", minutes);
        var invalid = new[] { Data("Groww", minutes), good with { IntervalInMinutes = 5 },
            good with { Candles = good.Candles.Skip(1).ToArray() },
            good with { Candles = [..good.Candles, good.Candles[0]] } };
        foreach (var leg in invalid)
        {
            Task<GrowwHistoricalCandles> Fetch(string _, GrowwHistoricalCandleRequest req, CancellationToken ct) =>
                Task.FromResult(leg);
            Assert.Null(await window.ReadAsync(Guid.NewGuid(), Symbol, true, Fetch, Fetch, default));
        }
        var future = new NiftyOptionWindow("Upstox", End.AddMinutes(1), minutes, clock);
        Assert.Null(await future.ReadAsync(Guid.NewGuid(), Symbol, false, Fail, Fail, default));
        Assert.Null(await window.ReadAsync(Guid.NewGuid(), Symbol, true,
            (_, _, _) => throw new GrowwApiException("throttled", statusCode: 429), Fail, default));
        window.Incomplete = true;
        Assert.False(window.CanRecover);
    }

    [Fact]
    public async Task MissingOptionalMomentumReferenceDoesNotHoldUpAValidClose()
    {
        var clock = new NiftyPremiumResponseRecoveryTests.Clock();
        var window = new NiftyOptionWindow("Groww", End, 6, clock);
        var latest = Data("Groww", 1);
        Assert.Same(latest, await window.ReadAsync(Guid.NewGuid(), Symbol, false,
            (_,_,_) => Task.FromResult(latest), Fail, default));
    }

    [Fact]
    public async Task SharedDeadlineAndCancellationStopReadsEvenIfFeedHangs()
    {
        var clock = new NiftyPremiumResponseRecoveryTests.Clock();
        var window = new NiftyOptionWindow("Upstox", End, 6, clock);
        using var budget = new NiftyOptionWindow.Deadline(clock, End, default);
        var never = new TaskCompletionSource<GrowwHistoricalCandles>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = window.ReadAsync(Guid.NewGuid(), Symbol, false, (_, _, _) => never.Task,
            (_, _, _) => { retry.TrySetResult(); return never.Task; }, budget.Token);
        clock.Advance(320);
        await retry.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(229);
        Assert.False(pending.IsCompleted);
        clock.Advance(1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            window.ReadAsync(Guid.NewGuid(), Symbol, false, Fail, Fail, budget.Token));
        Assert.False(NiftyOptionWindow.CanPreload(End, End.AddSeconds(5)));
        Assert.True(NiftyOptionWindow.CanPreload(End, End.AddSeconds(6)));
        Assert.False(NiftyOptionWindow.CanPreload(End, End.AddSeconds(40)));
    }
}
