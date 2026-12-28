using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Strategies;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// Only the observation-only study goes here. Decisions, risk and order
// records still commit synchronously in the trading transaction.
internal sealed partial class DirectionalObservationWriter(IServiceScopeFactory scopes,
    ILogger<DirectionalObservationWriter> logger) : BackgroundService
{
    internal sealed record Observation(string Market, Guid Instrument, DateTimeOffset At,
        StrategyPriceBar[] Bars, decimal Vwap, decimal High, decimal Low);
    private readonly Channel<Observation> queue = Channel.CreateBounded<Observation>(
        new BoundedChannelOptions(64) { SingleReader = true, AllowSynchronousContinuations = false });

    internal void Enqueue(string market, Guid instrument, DateTimeOffset at,
        IReadOnlyList<StrategyPriceBar> bars, decimal vwap, decimal high, decimal low)
    {
        if (!queue.Writer.TryWrite(new(market, instrument, at, [.. bars], vwap, high, low)))
            Skipped(logger, market, at, "queue full or stopped");
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        DrainAsync(async (row, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await DirectionalThesisShadowAudit.RecordAsync(
                scope.ServiceProvider.GetRequiredService<TradingDbContext>(), row.Market,
                row.Instrument, row.At, row.Bars, row.Vwap, row.High, row.Low, token);
        }, stoppingToken);

    internal async Task DrainAsync(Func<Observation, CancellationToken, Task> save, CancellationToken token)
    {
        await foreach (var row in queue.Reader.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try { await save(row, timeout.Token); }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Skipped(logger, row.Market, row.At, e.GetType().Name);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Writer.TryComplete();
        if (ExecuteTask is { IsCompleted: false } worker)
            await Task.WhenAny(worker, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
        await base.StopAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Directional observation skipped for {Market} at {At}: {Reason}")]
    private static partial void Skipped(ILogger logger, string market, DateTimeOffset at, string reason);
}
