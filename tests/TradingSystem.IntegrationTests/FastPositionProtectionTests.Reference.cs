using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.IntegrationTests;

public sealed partial class FastPositionProtectionTests
{
    private sealed class ReferenceLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => throw new NotSupportedException();
    }

    [DockerFact]
    public async Task NiftyReferenceRequiresTwentySharedCompleteDaysAndResumesPartialHistory()
    {
        var open = IndexEntrySession.Start(new DateOnly(2026, 12, 30));
        var improve = false;
        int requests = 0;
        var validDays = Enumerable.Range(1, 40).Select(d => open.AddDays(-d))
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(20).ToArray();
        Task<GrowwHistoricalCandles> Fetch(GrowwHistoricalCandleRequest req, CancellationToken _)
        {
            Interlocked.Increment(ref requests);
            var sensex = req.Exchange == "BSE";
            var bars = validDays.Where(day => day >= req.StartUtc && day < req.EndUtc &&
                    (!improve || sensex && day == validDays[0]))
                .SelectMany(day => Enumerable.Range(0, !improve && sensex && day == validDays[0] ? 374 : 375)
                    .Select(i => new GrowwHistoricalCandle(day.AddMinutes(i).ToOffset(TimeSpan.FromMinutes(330))
                        .ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
                        100, sensex ? 150 : 110, 90, 100, 0, null))).ToArray();
            return Task.FromResult(new GrowwHistoricalCandles(bars, null, 1));
        }
        await using var f = await Fixture.CreateAsync(history: Fetch);
        f.Clock.Now = open;
        await using var scope = f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var nifty = new Instrument(Guid.NewGuid(), "NSE", "NIFTY", InstrumentSegment.Cash, InstrumentType.Index, open);
        var sensex = new Instrument(Guid.NewGuid(), "BSE", "SENSEX", InstrumentSegment.Cash, InstrumentType.Index, open);
        nifty.UpdateIndexBrokerMetadata("1", "NSE-NIFTY");
        sensex.UpdateIndexBrokerMetadata("2", "BSE-SENSEX");
        db.Instruments.AddRange(nifty, sensex);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await db.SaveChangesAsync(limit.Token);
        var loader = new PeerTurnSessionRanges(f.Services.GetRequiredService<IServiceScopeFactory>(),
            new ReferenceLifetime(), f.Clock, NullLogger<PeerTurnSessionRanges>.Instance);
        Assert.Null(loader.Get(open));
        while (loader.Status(open)?.Stage is null or "Checking" or "ReadingStored" or "RecoveringNIFTY" or "RecoveringSENSEX")
            await Task.Delay(10, limit.Token);
        var partial = loader.Status(open)!;
        Assert.Equal("Incomplete", partial.Stage);
        Assert.Equal(19, partial.Shared.Length);
        Assert.Equal(20, partial.NiftyDays);
        Assert.Null(loader.Get(open));
        improve = true;
        var before = requests;
        PeerTurnSessionRanges.Reference? result;
        while ((result = loader.Get(open)) == null)
        {
            f.Clock.Now = f.Clock.Now.AddSeconds(11);
            await Task.Delay(10, limit.Token);
        }
        Assert.Equal(before + 1, requests);
        Assert.Equal(20m, result.NiftyRange);
        Assert.Equal(60m, result.SensexRange);
        Assert.Equal(validDays.Select(d => DateOnly.FromDateTime(d.UtcDateTime)), loader.Status(open)!.Shared);
        Assert.Same(result, loader.Get(open));
        Assert.Null(loader.Status(open.AddDays(1)));
    }
}
