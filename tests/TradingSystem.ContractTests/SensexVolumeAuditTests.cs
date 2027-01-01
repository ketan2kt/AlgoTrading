using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.MarketData;

namespace TradingSystem.ContractTests;

public sealed class SensexVolumeAuditTests
{
    private static readonly DateTimeOffset Open = new(2026, 12, 30, 3, 45, 0, TimeSpan.Zero);
    private static readonly GrowwHistoricalCandle Bar = new("2026-12-30T11:45:00", 82000, 82000, 82000, 82000, 40, null);

    [Fact]
    public void MatchExactCandleStartsAndKeepMissingConflictsAndZeroDistinct()
    {
        var conflict = Bar with { SourceTimestamp = "2026-12-30T11:46:00" };
        var minutes = SensexVolumeAudit.Compare(Open, new([Bar, Bar, conflict, conflict with { Volume = 0 },
            conflict, Bar with { SourceTimestamp = "2026-12-29T11:47:00" }], null, 1),
            new([Bar with { Volume = 0 }, conflict], null, 1) { Source = "Upstox" });
        Assert.Equal(375, minutes.Length);
        Assert.Equal(Open.AddMinutes(1), minutes[0].Close);
        Assert.Equal(Open.AddMinutes(375), minutes[^1].Close);
        Assert.Equal(40, minutes[150].Groww);
        Assert.Equal(0, minutes[150].Upstox);
        Assert.Equal(40, minutes[151].Upstox);
        Assert.Null(minutes[151].Groww);
        Assert.Null(minutes[152].Groww);
        Assert.Null(minutes[152].Upstox);
        var omitted = SensexVolumeAudit.Compare(Open, new([Bar with { Volume = 0, VolumeOmitted = true }], null, 1), null);
        Assert.Null(omitted[150].Groww);
    }

    [Fact]
    public async Task DoNotFetchDuringMarketHours()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var audit = new SensexVolumeAudit(provider.GetRequiredService<IServiceScopeFactory>(), new BeforeClose());
        Assert.Null(await audit.ReadAsync(CancellationToken.None));
    }

    private sealed class BeforeClose : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Open.AddMinutes(375).AddTicks(-1);
    }

    [Fact]
    public async Task IntradayReviewUsesOnlyObservedClosedRowsOfOneContractWithoutBrokerCalls()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var cache = new SensexVolumeReview();
        var audit = new SensexVolumeAudit(provider.GetRequiredService<IServiceScopeFactory>(), new BeforeClose(), cache);
        var id = Guid.NewGuid();
        var last = Open.AddMinutes(152);
        var next = Bar with { SourceTimestamp = "2026-12-30T11:46:00" };
        cache.Observe(id, "Groww", last, new([Bar, next], null, 1), "JAN");
        cache.Observe(id, "Upstox", last.AddMinutes(-1),
            new([Bar with { Volume = 0 }, next], null, 1) { Source = "Upstox" }, "JAN");
        cache.Observe(id, "Groww", last, new([next], null, 1), "JAN");
        var report = (await audit.ReadAsync(default))!;
        Assert.Equal(152, report.Minutes.Count);
        Assert.Equal(40, report.Minutes[150].Groww);
        Assert.Equal(0, report.Minutes[150].Upstox);
        Assert.Null(report.Minutes[151].Upstox);
        cache.Observe(Guid.NewGuid(), "Groww", last.AddMinutes(1), new([Bar,next], null, 1), "FEB");
        Assert.Null((await audit.ReadAsync(default))!.Minutes[150].Upstox);
    }

    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public async Task IsolateUnavailableOrWrongProvider(string source)
    {
        var timedOut = await SensexVolumeAudit.ReadProviderAsync(source, () => throw new TimeoutException());
        Assert.Equal("Timeout", timedOut.Status);
        Assert.Null(timedOut.Rows);
        var other = source == "Groww" ? "Upstox" : "Groww";
        var noSession = await SensexVolumeAudit.ReadProviderAsync(source,
            () => Task.FromResult<GrowwHistoricalCandles?>(null));
        Assert.Equal("SessionUnavailable", noSession.Status);
        var rows = new GrowwHistoricalCandles([Bar], null, 1) { Source = other };
        var invalid = await SensexVolumeAudit.ReadProviderAsync(source,
            () => Task.FromResult<GrowwHistoricalCandles?>(rows));
        Assert.Null(invalid.Rows);
        var valid = await SensexVolumeAudit.ReadProviderAsync(other,
            () => Task.FromResult<GrowwHistoricalCandles?>(rows));
        Assert.Same(rows, valid.Rows);
    }

    [Theory]
    [InlineData("Groww")]
    [InlineData("Upstox")]
    public async Task OneTimeoutDoesNotConsumeTheSecondWindow(string provider)
    {
        var rows = new GrowwHistoricalCandles([Bar], null, 1) { Source = provider };
        var calls = 0;
        Task<GrowwHistoricalCandles> Read(CancellationToken ct) =>
            ++calls == 1 ? throw new TaskCanceledException() : Task.FromResult(rows);

        Assert.Null(await GrowwSensexFuturesMarketDataService.ReadStandbyHistoryAsync(
            Read, 1, CancellationToken.None, CancellationToken.None));
        Assert.Same(rows, await GrowwSensexFuturesMarketDataService.ReadStandbyHistoryAsync(
            Read, 2, CancellationToken.None, CancellationToken.None));
        Assert.Equal(2, calls);
        await Assert.ThrowsAsync<TimeoutException>(() => GrowwSensexFuturesMarketDataService.ReadStandbyHistoryAsync(
            _ => throw new TimeoutException(), 2, CancellationToken.None, CancellationToken.None));
    }

    [Fact]
    public async Task DoNotRetryQuotaAuthOrShutdown()
    {
        foreach (var code in new[] { 401, 403, 429 })
            await Assert.ThrowsAsync<GrowwApiException>(() =>
                GrowwSensexFuturesMarketDataService.ReadStandbyHistoryAsync(
                    _ => throw new GrowwApiException("unavailable", statusCode: code),
                    1, CancellationToken.None, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GrowwSensexFuturesMarketDataService.ReadStandbyHistoryAsync(
                _ => throw new OperationCanceledException(), 1, new CancellationToken(true), new CancellationToken(true)));
    }
}
