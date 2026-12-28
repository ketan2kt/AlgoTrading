using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public class NiftyPremiumResponseRecoveryTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 14, 14, 15, 0, TimeSpan.FromMinutes(330));
    private static readonly NiftyAfternoonWindow Warning = new(End, 1m, 2m, 5, 3);
    private static readonly PremiumResponseWindow Put = new(End, 100m, 5, "NSE");
    private const string CallSymbol = "NSE-NIFTY-15Dec26-25500-CE";
    private const string PutSymbol = "NSE-NIFTY-15Dec26-25500-PE";

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = End;
        public override DateTimeOffset GetUtcNow() => Now;
        // Keep UTC, elapsed time and one-shot timers on the same clock. A
        // paused test worker must not accidentally simulate a late provider.
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => (Now - End).Ticks;
        public readonly System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Budgets = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<OneShot> timers = new();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Budgets.Enqueue(dueTime);
            var timer = new OneShot(Now + dueTime, callback, state);
            timers.Enqueue(timer);
            return timer;
        }
        public void Advance(int milliseconds)
        {
            Now = Now.AddMilliseconds(milliseconds);
            foreach (var timer in timers) timer.FireIfDue(Now);
        }
        private sealed class OneShot(DateTimeOffset due, TimerCallback callback, object? state) : ITimer
        {
            private int done;
            public void FireIfDue(DateTimeOffset now)
            {
                if (now >= due && Interlocked.Exchange(ref done, 1) == 0) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref done, 1);
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    private static GrowwHistoricalCandles Rows(string source, int count = 6, decimal close = 130m) => new(
        Enumerable.Range(0, count).Select(i => new GrowwHistoricalCandle($"2026-12-14T14:{9+i:00}:00",
            100, 135, i == 5 ? 70 : 98, i == 5 ? close : 101, 10, null)).ToArray(), close, 1) { Source = source };

    private static Task<GrowwHistoricalCandles> Unexpected(string _, GrowwHistoricalCandleRequest request,
        CancellationToken token) => throw new Xunit.Sdk.XunitException("Unnecessary history read");

    [Theory]
    [InlineData("Groww", true)]
    [InlineData("Upstox", false)]
    public async Task ReusesOnlyTheExactCompleteContract(string source, bool put)
    {
        using var panel = new NiftyEntryPremium(source, End, new Clock(), default);
        panel.Remember(CallSymbol, Rows(source, close: 118m));
        panel.Remember(PutSymbol, Rows(source));
        var result = await panel.ReadAsync(put ? Put : null, Warning, put ? PutSymbol : CallSymbol,
            End.AddSeconds(1), Unexpected, Unexpected, true);
        Assert.Equal(put ? 32m : 20m, result.PremiumRise);
        Assert.Equal(put, result.Response != null);
        Assert.True(panel.Reused);
        Assert.Equal(0, panel.Reads);
    }

    [Theory]
    [InlineData("Groww", true)]
    [InlineData("Upstox", false)]
    public async Task MissingLatestUsesOneUncachedRetryOnSameDatedStrike(string source, bool fromPair)
    {
        using var panel = new NiftyEntryPremium(source, End, new Clock(), default);
        if (fromPair) panel.Remember(PutSymbol, Rows(source, 5));
        var result = await panel.ReadAsync(Put, Warning, PutSymbol, End.AddSeconds(1),
            (_, _, _) => Task.FromResult(Rows(source, 5)), (provider, request, _) =>
            {
                Assert.Equal(source, provider);
                Assert.Equal(new GrowwHistoricalCandleRequest("NSE", "FNO", PutSymbol,
                    End.AddMinutes(-6), End, "1minute"), request);
                return Task.FromResult(Rows(source, close: 115));
            }, true);
        Assert.Equal(17m, result.PremiumRise);
        Assert.Equal(source, result.RiseSource);
        Assert.True(result.Response!.Reject);
        Assert.Equal(fromPair ? 1 : 2, panel.Reads);
    }

    [Theory]
    [InlineData("Groww", "Upstox")]
    [InlineData("Upstox", "Groww")]
    public async Task IndependentBackupCannotReplacePutDecisionOrBlendPartialWindows(string source, string other)
    {
        var partial = Rows(source) with { Candles = [Rows(source).Candles[0], Rows(source).Candles[5]] };
        foreach (var complete in new[] { false, true })
        {
            using var panel = new NiftyEntryPremium(source, End, new Clock(), default);
            var backup = Rows(other, close: 120);
            if (!complete) backup = backup with { Candles = backup.Candles.Skip(1).Take(4).ToArray() };
            var result = await panel.ReadAsync(Put, Warning, PutSymbol, End.AddSeconds(1),
                (_, _, _) => Task.FromResult(partial),
                (feed, _, _) => Task.FromResult(feed == source ? partial : backup), true);
            Assert.Equal(source, result.Response!.Source);
            Assert.False(result.Response.Reject);
            Assert.Equal(complete ? 22m : (decimal?)null, result.PremiumRise);
            Assert.Equal(complete ? other : null, result.RiseSource);
            Assert.Equal(complete, result.Unavailable == null);
        }
    }

    [Fact]
    public async Task SlowPrimaryDoesNotHoldUpCallWhenBackupIsComplete()
    {
        var clock = new Clock();
        using var panel = new NiftyEntryPremium("Groww", End, clock, default);
        var waiting = new TaskCompletionSource<GrowwHistoricalCandles>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = panel.ReadAsync(null, Warning, CallSymbol, End.AddMinutes(1),
            (_, _, token) =>
            {
                token.Register(() => canceled.TrySetResult());
                return waiting.Task;
            }, (source, _, _) => Task.FromResult(Rows(source)), true);
        clock.Advance(44);
        Assert.Equal(1, panel.Reads);
        Assert.False(pending.IsCompleted);
        clock.Advance(1);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, panel.Reads);
        Assert.Equal("Upstox", result.RiseSource);
        Assert.Equal(32m, result.PremiumRise);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        waiting.SetResult(Rows("Groww", close: 119));
        Assert.Equal(32m, result.PremiumRise);
    }

    [Fact]
    public async Task BothStalledFeedsShareOneDeadlineEvenWhenTheyIgnoreCancellation()
    {
        var clock = new Clock();
        using var panel = new NiftyEntryPremium("Upstox", End, clock, default);
        var never = new TaskCompletionSource<GrowwHistoricalCandles>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = panel.ReadAsync(Put, Warning, PutSymbol, End.AddMinutes(1),
            (_, _, _) => never.Task, (_, _, _) => { fallbackStarted.TrySetResult(); return never.Task; }, true);
        clock.Advance(45);
        await fallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(154);
        Assert.False(pending.IsCompleted);
        clock.Advance(1);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(result.PremiumRise);
        Assert.NotNull(result.Unavailable);
        Assert.False(result.Response!.Reject);
        Assert.Equal(2, panel.Reads);
        Assert.Collection(clock.Budgets,
            primary => Assert.Equal(TimeSpan.FromMilliseconds(200), primary),
            delay => Assert.Equal(TimeSpan.FromMilliseconds(45), delay),
            backup => Assert.Equal(TimeSpan.FromMilliseconds(155), backup));
    }

    [Fact]
    public async Task DelayedWorkerCannotStartABackupAfterTheDeadline()
    {
        var clock = new Clock();
        using var panel = new NiftyEntryPremium("Groww", End, clock, default);
        var never = new TaskCompletionSource<GrowwHistoricalCandles>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = panel.ReadAsync(null, Warning, CallSymbol, End.AddMinutes(1),
            (_, _, _) => never.Task, Unexpected, true);
        clock.Advance(294);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, panel.Reads);
        Assert.Null(result.PremiumRise);
        Assert.NotNull(result.Unavailable);
    }

    [Fact]
    public async Task ShortRemainingSignalLifeCapsHistoryAndForbidsLateRecovery()
    {
        var clock = new Clock();
        using var panel = new NiftyEntryPremium("Groww", End, clock, default);
        var result = await panel.ReadAsync(Put, Warning, PutSymbol, End.AddMilliseconds(25),
            (_, _, _) =>
            {
                clock.Now = End.AddMilliseconds(26);
                return Task.FromResult(Rows("Groww"));
            }, Unexpected, true);
        Assert.Null(result.PremiumRise);
        Assert.NotNull(result.Response!.Unavailable);
        Assert.Equal(1, panel.Reads);
        Assert.All(clock.Budgets, budget => Assert.True(budget <= TimeSpan.FromMilliseconds(25)));
    }

    [Fact]
    public async Task NoLateOrWrongFeedEvidenceAndNoReadsAfterCancellation()
    {
        var clock = new Clock();
        using var stop = new CancellationTokenSource();
        using var panel = new NiftyEntryPremium("Groww", End, clock, stop.Token);
        panel.Remember(CallSymbol, Rows("Upstox"));
        var wrong = await panel.ReadAsync(null, Warning, CallSymbol, End.AddSeconds(1),
            (_, _, _) => Task.FromResult(Rows("Upstox")), Unexpected, false);
        Assert.Null(wrong.PremiumRise);
        var late = await panel.ReadAsync(null, Warning, CallSymbol, End.AddSeconds(1),
            (_, _, _) =>
            {
                clock.Now = End.AddMilliseconds(201);
                return Task.FromResult(Rows("Groww"));
            }, Unexpected, true);
        Assert.Null(late.PremiumRise);
        Assert.Equal(2, panel.Reads);
        await panel.ReadAsync(null, Warning, CallSymbol, clock.Now, Unexpected, Unexpected, true);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            panel.ReadAsync(null, Warning, CallSymbol, End.AddSeconds(1), Unexpected, Unexpected, true));
    }
}
