using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// No archive, database scans or order calls. Protection loops declare the exact contracts
// they are managing. Expiring demand and independent lanes also work without a browser.
internal sealed class HeldPositionBookWorker(ProtectionQuoteCache cache, IGrowwReadOnlyGateway groww,
    UpstoxPaperDataClient upstox, PaperDataSource sources, TimeProvider clock, ILogger<HeldPositionBookWorker> logger) : BackgroundService
{
    private static readonly string[] Markets = ["nifty", "sensex", "bank-nifty"];
    protected override Task ExecuteAsync(CancellationToken token) =>
        Task.WhenAll(Markets.Select(m => RunMarketAsync(m, token)));

    private async Task RunMarketAsync(string market, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        var nextGroww = DateTimeOffset.MinValue;
        var nextUpstox = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(token))
        {
            var now = clock.GetUtcNow();
            foreach (var contract in cache.Held(market, now))
            {
                if (cache.TryGetObservation(contract, now, out var existing) && now - existing.ReceivedAtUtc < TimeSpan.FromSeconds(2)) continue;
                var backupFirst = sources.GetSource(market) == "Upstox";
                foreach (var backup in new[] { backupFirst, !backupFirst })
                {
                    if (backup ? !upstox.Enabled || now < nextUpstox : now < nextGroww) continue;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    try
                    {
                        if (backup) await upstox.GetQuoteAsync(contract, timeout.Token);
                        else await groww.GetQuoteAsync(contract, timeout.Token);
                        // Only an actual provider response populates the cache; never restamp a cached book.
                        if (cache.TryGet(contract, clock.GetUtcNow(), out _)) break;
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        if (backup) nextUpstox = clock.GetUtcNow().AddSeconds(5);
                        else nextGroww = clock.GetUtcNow().AddSeconds(5);
                        Unavailable(logger, market, backup ? "Upstox" : "Groww", error.GetType().Name, null);
                    }
                }
            }
        }
    }

    private static readonly Action<ILogger,string,string,string,Exception?> Unavailable =
        LoggerMessage.Define<string,string,string>(LogLevel.Debug, new EventId(6790, "HeldOptionBookUnavailable"),
            "{Market} held-position book temporarily unavailable from {Provider}: {Reason}");
}
