using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomatedPaperTradingService
{
    internal sealed record EntryOption(NiftyOptionContractCandidate Contract, NiftyAfternoonWindow? Warning,
        PremiumResponseWindow? Response, Lazy<Task<EntryPremiumResponse.Evidence>> Evidence);

    internal async Task<EntryOption?> PrepareOptionAsync(TradingDbContext db, IGrowwReadOnlyGateway growwGateway,
        NiftyEntryPremium entryPremium, StrategySignal candidate, Guid? momentumContract, decimal currentPrice,
        DateOnly tradingDay, bool directional, StrategyPriceBar[] sessionBars, int intervalSeconds,
        DateTimeOffset candleDecisionTime, bool preload, CancellationToken cancellationToken)
    {
        var candidates = await db.Instruments.AsNoTracking().Where(value =>
                value.Exchange == "NSE" && value.Segment == InstrumentSegment.FuturesAndOptions &&
                (value.Type == InstrumentType.CallOption || value.Type == InstrumentType.PutOption) &&
                value.TradingSymbol.StartsWith("NIFTY") &&
                value.IsActive && value.ExpiryDate != null && value.StrikePrice != null)
            .Select(value => new
            {
                Contract = new NiftyOptionContractCandidate(value.Id, value.TradingSymbol, value.Type,
                    value.ExpiryDate!.Value, value.StrikePrice!.Value, value.LotSize, value.TickSize),
                value.GrowwSymbol
            })
            .ToListAsync(cancellationToken);
        // Never switch away from the ATM pair that justified this specific candidate.
        var selectedOption = momentumContract is { } pinned &&
            (NiftyMomentumPolicy.Owns(candidate.StrategyId) || NiftyForecastPolicy.Owns(candidate.StrategyId))
            ? candidates.SingleOrDefault(c => c.Contract.InstrumentId == pinned)?.Contract
            : NiftyOptionContractSelector.Select(
            candidates.Select(c => c.Contract).ToArray(), candidate.Direction, currentPrice, tradingDay,
            new NiftyOptionSelectionOptions(options.Value.MaximumOptionDaysToExpiry,
                options.Value.ExpiryDayInTheMoneySteps, options.Value.NormalInTheMoneySteps,
                options.Value.OptionStrikeStep) with
            {
                NormalInTheMoneySteps = directional
                    ? Math.Max(1, options.Value.NormalInTheMoneySteps)
                    : options.Value.NormalInTheMoneySteps
            });
        if (selectedOption == null) return null;
        var afternoon = NiftyAfternoonEntryPolicy.Prepare(candidate.StrategyId, selectedOption.Type,
            sessionBars, intervalSeconds, candleDecisionTime);
        var responseWindow = candidate.StrategyId.StartsWith("selective-hedge-", StringComparison.Ordinal) ? null :
            OptionPremiumResponsePolicy.Prepare("nifty", selectedOption.Type, sessionBars,
                intervalSeconds, candleDecisionTime);
        var premiumDeadline = candidate.Opportunity is { } opportunity && opportunity.ExpiresAtUtc < candidate.ExpiresAtUtc
            ? opportunity.ExpiresAtUtc : candidate.ExpiresAtUtc;
        var symbol = candidates.Single(c => c.Contract.InstrumentId == selectedOption.InstrumentId).GrowwSymbol;
        var read = new Lazy<Task<EntryPremiumResponse.Evidence>>(() =>
            entryPremium.ReadAsync(responseWindow, afternoon, symbol, growwGateway, premiumDeadline));
        if (preload) _ = read.Value;
        return new(selectedOption, afternoon, responseWindow, read);
    }

    // The reference loaders may still be running at the close. Retain only
    // closed data and bind the exact session reference on an idle heartbeat.
    private sealed record PendingForecast(string Source, DateTimeOffset End, StrategyPriceBar[] Bars,
        Candle[] Futures, int Forecasts);
    private sealed record ForecastWarm(NiftyOptionWindow Window, Task Work, int Pass);
    private PendingForecast? nextForecast;
    private ForecastWarm? forecastWarm;

    // Called only on an idle heartbeat after a completed decision. No new
    // service, polling loop, order-capable context or cross-session storage.
    internal Task? WarmNextForecast(ForecastSeed seed, string source, CancellationToken stopping)
    {
        var now = timeProvider.GetUtcNow();
        if (seed.Source != source || stopping.IsCancellationRequested || forecastWarm?.Work.IsCompleted == false)
            return null;
        var prior = forecastWarm?.Window.Matches(source, seed.End, 13) == true ? forecastWarm : null;
        // One late pass for a missed heartbeat, delayed references, or an incomplete
        // preload. Keep good legs and finish before the next close. Never retry a throttle.
        var late = now >= seed.End.AddSeconds(40) && now < seed.End.AddSeconds(50);
        if (prior != null && (!late || prior.Pass >= 2 || !prior.Window.CanRecover)) return null;
        if (!late && !NiftyOptionWindow.CanPreload(seed.End, now)) return null;
        var window = prior?.Window ?? new NiftyOptionWindow(source, seed.End, 13, timeProvider);
        window.Incomplete = true;
        forecastWarm = new(window, Task.Run(() => WarmAsync(), CancellationToken.None), late ? 2 : 1);
        return forecastWarm.Work;

        async Task WarmAsync()
        {
            try
            {
                var start = timeProvider.GetUtcNow();
                var remaining = seed.End.AddSeconds(56) - start;
                if (remaining <= TimeSpan.Zero || start < seed.End.AddSeconds(6) || source != DataSource) return;
                using var timer = new CancellationTokenSource(remaining < TimeSpan.FromSeconds(12)
                    ? remaining : TimeSpan.FromSeconds(12), timeProvider);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping, timer.Token);
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                var gateway = PaperMarketDataGateway.Resolve(scope.ServiceProvider);
                window.Incomplete = false;
                await ReadForecastInputsAsync(db, gateway, seed, window, true, limit.Token);
                if (late || !window.Incomplete || !window.CanRecover) return;
                // A delayed peer or strike must not leave every later wing
                // cold. Retry once while idle, reusing successful legs.
                await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, limit.Token);
                if (source == DataSource && NiftyOptionWindow.CanPreload(seed.End, timeProvider.GetUtcNow()))
                {
                    window.Incomplete = false;
                    await ReadForecastInputsAsync(db, gateway, seed, window, true, limit.Token);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception e)
            {
                window.Incomplete = true;
                var failure = e.GetType().Name;
                PreloadMiss(logger, failure);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Nifty option preload unavailable ({Failure}); using bounded foreground recovery.")]
    private static partial void PreloadMiss(ILogger logger, string failure);
}
