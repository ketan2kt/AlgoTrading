using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed partial class GrowwSensexFuturesMarketDataService
{
    private sealed class ContractSlot
    {
        internal Task<CloseContracts?>? Pending;
    }

    internal static TimeSpan HistoryBudget(DateTimeOffset now, bool fast, bool closingBar)
    {
        var normal = TimeSpan.FromSeconds(8);
        if (!fast || closingBar) return normal;
        var remaining = NiftyClosedMinuteRefresh.CloseAt(now).AddMinutes(1) - now;
        return remaining < normal ? remaining : normal;
    }

    private async Task RunMarketClockAsync(TradingMarketDefinition market, CancellationToken token)
    {
        var slot = new ContractSlot();
        if (nifty == null)
        {
            await RunMinutesAsync(market, slot, token);
            return;
        }
        // The history reader can be waiting for the prior minute when the
        // next look-up is due. Never queue prefetch behind that reader.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var prepare = Task.Run(() => PrepareLoopAsync(market, slot, linked.Token), linked.Token);
        try { await RunMinutesAsync(market, slot, token); }
        finally
        {
            await linked.CancelAsync();
            try { await prepare; }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        }
    }

    internal static DateTimeOffset PreparationAt(DateTimeOffset close, bool cold) =>
        close.AddSeconds(cold ? -8 : -1);

    private async Task PrepareLoopAsync(TradingMarketDefinition market, ContractSlot slot, CancellationToken token)
    {
        var cold = true;
        var next = NiftyClosedMinuteRefresh.CloseAt(timeProvider.GetUtcNow()).AddMinutes(1);
        while (!token.IsCancellationRequested)
        {
            var wait = PreparationAt(next, cold) - timeProvider.GetUtcNow();
            if (wait > TimeSpan.Zero) await Task.Delay(wait, timeProvider, token);
            var now = timeProvider.GetUtcNow();
            if (now < next && MinuteDue(market, TimeZoneInfo.ConvertTime(next, IndiaTimeZone), out _))
            {
                var task = PrepareContractsAsync(market, next, cold, token);
                Volatile.Write(ref slot.Pending, task);
                cold = await task == null;
            }
            var current = NiftyClosedMinuteRefresh.CloseAt(timeProvider.GetUtcNow());
            next = (current > next ? current : next).AddMinutes(1);
        }
    }

    // One short-lived read per market, before the close. No broker requests
    // here. A pending/faulted query must not hold the clock or leak into a
    // subsequent minute. Consumers still validate the actual candle identities.
    internal sealed record CloseContracts(DateTimeOffset Close, Instrument Cash, Instrument Future)
    {
        internal static CloseContracts? Ready(Task<CloseContracts?>? pending,
            TradingMarketDefinition market, DateTimeOffset now)
        {
            if (pending?.IsCompletedSuccessfully != true || pending.Result is not { } pair ||
                now < pair.Close || now >= pair.Close.AddSeconds(1) ||
                pair.Cash is not { IsActive: true, Type: InstrumentType.Index, GrowwSymbol: not null } ||
                pair.Future is not { IsActive: true, Type: InstrumentType.Future, GrowwSymbol: not null, ExpiryDate: { } expiry } ||
                pair.Cash.Exchange != market.Exchange || pair.Cash.TradingSymbol != market.UnderlyingSymbol ||
                pair.Future.Exchange != market.Exchange ||
                !pair.Future.TradingSymbol.StartsWith(market.ExecutionUnderlying, StringComparison.Ordinal) ||
                expiry < DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, IndiaTimeZone).Date))
                return null;
            return pair;
        }
    }

    internal static async Task<CloseContracts?> ReadContractsAsync(TradingDbContext db,
        TradingMarketDefinition market, DateTimeOffset close, CancellationToken token)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(close, IndiaTimeZone).Date);
        var active = db.Instruments.AsNoTracking().Where(i => i.IsActive && i.Exchange == market.Exchange);
        var cash = active.Where(i => i.Type == InstrumentType.Index && i.TradingSymbol == market.UnderlyingSymbol);
        var future = active.Where(i => i.Type == InstrumentType.Future &&
                i.TradingSymbol.StartsWith(market.ExecutionUnderlying) && i.ExpiryDate >= day)
            .OrderBy(i => i.ExpiryDate).ThenBy(i => i.TradingSymbol).Take(1);
        var pair = await cash.Concat(future).ToArrayAsync(token);
        if (pair.Length != 2 || pair.SingleOrDefault(i => i.Type == InstrumentType.Future) is not { } contract)
            return null;
        return new(close, pair.Single(i => i.Type == InstrumentType.Index), contract);
    }

    private async Task<CloseContracts?> PrepareContractsAsync(TradingMarketDefinition market,
        DateTimeOffset close, bool cold, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(cold ? 6000 : 650));
            await using var scope = scopeFactory.CreateAsyncScope();
            return await ReadContractsAsync(scope.ServiceProvider.GetRequiredService<TradingDbContext>(),
                market, close, timeout.Token);
        }
        catch (Exception e) when (Execution.NiftyOptionWindow.Recoverable(e))
        {
            // Optional prefetch only; the foreground lookup retains reporting.
            return null;
        }
    }
}
