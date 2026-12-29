using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed class ShadowExecutionMonitor(ShadowEntryQueue queue, IShadowRouteProbe probe,
    ProtectionQuoteCache books, IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<ShadowExecutionMonitor> logger) : BackgroundService
{
    internal const string ActionName = "ShadowExecutionV1";

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(queue.Reader.ReadAllAsync(stoppingToken),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken }, RecordAsync);

    internal async ValueTask RecordAsync(ShadowEntry entry, CancellationToken token)
    {
        try
        {
            var rows = await Task.WhenAll(MeasureAsync(entry, "Groww", token), MeasureAsync(entry, "Upstox", token));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.AuditLogs.Add(Audit(entry, rows));
            await db.SaveChangesAsync(token);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Failed(logger, entry.SourceId, e.GetType().Name, null);
        }
    }

    internal static AuditLog Audit(ShadowEntry entry, DailyShadowExecution[] rows) =>
        new(Guid.NewGuid(), "shadow", ActionName, "PaperEntry", entry.SourceId.ToString("N"),
            "Read-only route and displayed depth; no execution.", "{}", JsonSerializer.Serialize(rows),
            entry.SourceId.ToString("N"), entry.PaperAt);

    internal async Task<DailyShadowExecution> MeasureAsync(ShadowEntry entry, string broker, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        ShadowRoute route;
        try
        {
            route = await probe.ReadAsync(broker, entry.Market, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { route = new("Timed out"); }
        catch (Exception) when (!token.IsCancellationRequested) { route = new("Read failed"); }

        // Prefer the existing book, then try one spare read, never another provider's price.
        var contract = entry.Contract;
        var triedSpareRead = false;
        while (true)
        {
            var now = clock.GetUtcNow();
            books.TryGetObservation(contract, now, out var observation, requiredSource: broker);
            var row = Evaluate(entry, broker, route, now, observation);
            if (route.Milliseconds is null || row.BookStatus != "No fresh book" || timeout.IsCancellationRequested)
                return row;
            if (!triedSpareRead)
            {
                triedSpareRead = true;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    budget.CancelAfter(TimeSpan.FromMilliseconds(650));
                    var extra = await SpareBookAsync(contract, broker, budget.Token).WaitAsync(budget.Token);
                    if (extra is not null)
                    {
                        var sampled = Evaluate(entry, broker, route, clock.GetUtcNow(), extra);
                        if (sampled.BookStatus != "No fresh book") return sampled;
                    }
                }
                catch (Exception) when (!token.IsCancellationRequested) { /* Continue passively. */ }
                continue;
            }
            try { await Task.Delay(40, timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return row; }
        }
    }

    private async Task<HistoricalQuoteObservation?> SpareBookAsync(GrowwQuoteRequest contract, string broker,
        CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (broker == "Upstox")
            return await services.GetRequiredService<UpstoxPaperDataClient>().ReadShadowAsync(contract, token);
        if (services.GetRequiredService<IGrowwReadOnlyGateway>() is not GrowwReadOnlyGateway gateway) return null;
        var access = await services.GetRequiredService<IGrowwTokenVault>().GetValidTokenAsync(token);
        if (string.IsNullOrWhiteSpace(access)) return null;
        var quote = await gateway.ReadShadowAsync(contract, access, token);
        return quote is null ? null : new(Guid.Empty, clock.GetUtcNow(), contract, quote);
    }

    internal static DailyShadowExecution Evaluate(ShadowEntry entry, string broker, ShadowRoute route,
        DateTimeOffset now, HistoricalQuoteObservation? book)
    {
        static long Ms(TimeSpan span) => (long)Math.Ceiling(span.TotalMilliseconds);
        var clockValid = entry.Decision <= entry.PaperAt && entry.PaperAt <= now;
        long? paper = clockValid && entry.Strategy == "Intraday" ? Ms(entry.PaperAt - entry.Decision) : null;
        var ask = book?.Quote.OfferPrice;
        var available = book?.Quote.OfferQuantity;
        var source = book?.DepthSourceAtUtc ?? book?.BrokerObservedAtUtc ?? book?.Quote.ObservedAtUtc ??
            GrowwQuoteTimestamp.ToUtc(book?.Quote.LastTradeTimeEpochMilliseconds);
        var fresh = book is not null && book.Request == entry.Contract && book.Quote.Source == broker &&
            ProtectionQuoteCache.IsFresh(book, now) && book.ReceivedAtUtc >= entry.Decision &&
            now - book.ReceivedAtUtc <= TimeSpan.FromSeconds(1) && source is { } at &&
            at <= book.ReceivedAtUtc && now - at <= TimeSpan.FromSeconds(2);
        var status = !clockValid ? "Clock mismatch" : !fresh ? "No fresh book" :
            available < entry.Quantity ? "Thin offer" :
            ask > AutomaticLiveExecutionService.DirectionalLimitPrice(Direction.Buy, entry.PaperPrice)
                ? "Above limit" : "OK";
        var ready = status == "OK" && route.Status == "OK" && route.Milliseconds.HasValue;
        return new(entry.SourceId, entry.Market, entry.Strategy, entry.Symbol, entry.Quantity,
            entry.PaperPrice, entry.Decision, broker, paper, route.Milliseconds,
            ready ? Ms(now - entry.Decision) : null, fresh ? ask : null, fresh ? available : null,
            ready ? decimal.Round((ask!.Value - entry.PaperPrice) * entry.Quantity, 2) : null,
            route.Status, status, fresh ? book!.ReceivedAtUtc : null, fresh ? source : null);
    }

    private static readonly Action<ILogger, Guid, string, Exception?> Failed =
        LoggerMessage.Define<Guid, string>(LogLevel.Warning, new EventId(6913, "ShadowUnavailable"),
            "Shadow measurement unavailable for entry {SourceId}: {Reason}");
}
