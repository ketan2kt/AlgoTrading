using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public class EntryPremiumResponseTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 14, 10, 15, 0, TimeSpan.FromHours(5.5));
    private static readonly PremiumResponseWindow Window = new(End, 40, 5, "NSE");
    private const string Contract = "NSE-BANKNIFTY-29Dec26-64200-PE";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = End;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static GrowwHistoricalCandles Rows(string provider) => new(
        [new("2026-12-14T10:09:00", 100, 101, 99, 100, 10, null),
         new("2026-12-14T10:14:00", 105, 110, 100, 108, 10, null)], 108, 1) { Source = provider };

    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public async Task UsesTheExactDatedContractAndTheSelectedFeed(string source)
    {
        var result = await EntryPremiumResponse.ReadAsync(Window, Contract, source, (provider, request, _) =>
        {
            Assert.Equal(source, provider);
            Assert.Equal(new GrowwHistoricalCandleRequest("NSE", "FNO", Contract,
                End.AddMinutes(-6), End, "1minute"), request);
            return Task.FromResult(Rows(source));
        }, new Clock(), null, default);
        Assert.True(result!.Reject);
        Assert.Equal(8, result.Gain);
    }

    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public async Task SensexReadsElevenClosedBarsOnBseForTenMinuteChange(string source)
    {
        const string symbol = "BSE-SENSEX-17Dec26-84300-PE";
        var window = new PremiumResponseWindow(End, 40, 10, "BSE");
        var result = await EntryPremiumResponse.ReadAsync(window, symbol, source, (provider, request, _) =>
        {
            Assert.Equal(source, provider);
            Assert.Equal(new GrowwHistoricalCandleRequest("BSE", "FNO", symbol,
                End.AddMinutes(-11), End, "1minute"), request);
            return Task.FromResult(new GrowwHistoricalCandles(
                [new("2026-12-14T10:04:00", 100, 101, 99, 100, 10, null),
                 new("2026-12-14T10:14:00", 105, 110, 100, 108, 10, null)], 108, 1) { Source = provider });
        }, new Clock(), null, default);
        Assert.True(result!.Reject);
        Assert.Equal(8m, result.Gain);
    }

    [Fact]
    public async Task NiftyAfternoonEvidenceUsesOnePinnedReadAndNoSyntheticCallResponse()
    {
        var end = End.AddHours(4);
        var afternoon = new NiftyAfternoonWindow(end, 1m, 2m, 4, 2);
        var putWindow = new PremiumResponseWindow(end, 100m, 5, "NSE");
        foreach (var source in new[] { "Groww", "Upstox" })
        foreach (var put in new[] { true, false })
        {
            var symbol = "NSE-NIFTY-15Dec26-25500-" + (put ? "PE" : "CE");
            var calls = 0;
            var candles = Enumerable.Range(0, 6).Select(i => new GrowwHistoricalCandle(
                $"2026-12-14T14:{9+i:00}:00", 100m, 115m, i == 5 ? 70m : 98m,
                i == 5 ? 113m : 101m, 12, null)).ToArray();
            async Task<EntryPremiumResponse.Evidence> Read(GrowwHistoricalCandle[] rows, string feed) =>
                await EntryPremiumResponse.ReadEvidenceAsync(put ? putWindow : null, afternoon, symbol, source,
                    (provider, request, _) =>
                    {
                        calls++;
                        Assert.Equal(source, provider);
                        Assert.Equal(new GrowwHistoricalCandleRequest("NSE", "FNO", symbol,
                            end.AddMinutes(-6), end, "1minute"), request);
                        return Task.FromResult(new GrowwHistoricalCandles(rows, 113, 1) { Source = feed });
                    }, new Clock { Now = end }, null, default);

            var result = await Read(candles.Reverse().ToArray(), source);
            Assert.Equal(1, calls);
            Assert.Equal(15m, result.PremiumRise);
            if (put) Assert.True(result.Response!.Reject);
            else Assert.Null(result.Response);
            var missing = await Read([candles[0], candles[^1]], source);
            Assert.Null(missing.PremiumRise);
            if (put) Assert.True(missing.Response!.Reject);
            Assert.Null((await Read(candles, source == "Groww" ? "Upstox" : "Groww")).PremiumRise);
            Assert.Null((await Read([..candles, candles[1]], source)).PremiumRise);
            Assert.Null((await Read([candles[0] with { Volume = 0 }, ..candles[1..]], source)).PremiumRise);
        }
    }

    [Fact]
    public async Task MissingEvidenceDoesNotSwitchTheFeedOrRejectAnEntry()
    {
        foreach (var history in new[] { Rows("Upstox"), Rows("Groww") with { IntervalInMinutes = 5 },
                     Rows("Groww") with { Candles = [] } })
        {
            int calls = 0;
            var result = await EntryPremiumResponse.ReadAsync(Window, Contract, "Groww",
                (_, _, _) => { calls++; return Task.FromResult(history); }, new Clock(), null, default);
            Assert.False(result!.Reject);
            Assert.NotNull(result.Unavailable);
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task NoReadIfOutOfScopeExpiredOrMissingIdentifier()
    {
        Task<GrowwHistoricalCandles> Unexpected(string provider, GrowwHistoricalCandleRequest r,
            CancellationToken token) => throw new Xunit.Sdk.XunitException("Unnecessary read");
        Assert.Null(await EntryPremiumResponse.ReadAsync(null, Contract, "Groww", Unexpected, new Clock(), null, default));
        Assert.False((await EntryPremiumResponse.ReadAsync(Window, Contract, "Groww", Unexpected,
            new Clock(), End, default))!.Reject);
        Assert.False((await EntryPremiumResponse.ReadAsync(Window, null, "Groww", Unexpected,
            new Clock(), null, default))!.Reject);
    }

    [Fact]
    public async Task LateResponseCannotOverrideDeadlineOrCallerCancellation()
    {
        var clock = new Clock();
        var late = await EntryPremiumResponse.ReadAsync(Window, Contract, "Groww", (_, _, _) =>
        {
            clock.Now = End.AddMilliseconds(100);
            return Task.FromResult(Rows("Groww"));
        }, clock, End.AddMilliseconds(50), default);
        Assert.False(late!.Reject);
        var slow = await EntryPremiumResponse.ReadAsync(Window, Contract, "Groww",
            (_, _, _) => new TaskCompletionSource<GrowwHistoricalCandles>().Task, new Clock(),
            End.AddMilliseconds(20), default);
        Assert.False(slow!.Reject);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EntryPremiumResponse.ReadAsync(
            Window, Contract, "Groww", (_, _, _) =>
            {
                cancel.Cancel();
                return Task.FromResult(Rows("Groww"));
            }, new Clock(), null, cancel.Token));
    }
}
