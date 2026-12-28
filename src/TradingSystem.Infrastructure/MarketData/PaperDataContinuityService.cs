using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Infrastructure.Broker;

namespace TradingSystem.Infrastructure.MarketData;

// Warm native candle streams before changing preference. Existing collectors
// keep running, and switching never resets the paper position/risk ledger.
internal sealed partial class PaperDataContinuityService(UpstoxPaperDataClient backup,
    IGrowwReadOnlyGateway primary, PaperDataSource source, IServiceScopeFactory scopes,
    GrowwQuoteNormalizer normalizer, TimeProvider clock, ILogger<PaperDataContinuityService> logger,
    NiftyDecisionFeed? nifty = null) : BackgroundService
{
    private static readonly string[] Markets = ["NIFTY", "SENSEX"];
    private readonly NativeHistoryWindow historyWindow = new();
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!backup.Enabled) return;
        await Task.WhenAll(Markets.Select(market => RunMarketAsync(market, stoppingToken)));
    }

    private async Task RunMarketAsync(string market, CancellationToken stoppingToken)
    {
        var recovery = new PaperProviderRecovery();
        while (!stoppingToken.IsCancellationRequested)
        {
            var began = clock.GetUtcNow();
            try
            {
                using var prepare = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                prepare.CancelAfter(TimeSpan.FromMinutes(2));
                await source.EnsureMarketAsync(market, prepare.Token);
                var now = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
                if (now.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
                    now.TimeOfDay >= new TimeSpan(9, 0, 0) && now.TimeOfDay <= new TimeSpan(15, 30, 0))
                {
                    // Separate provider clients and DbContexts. A slow Upstox
                    // request must not consume the Groww recovery window.
                    var onBackup = source.GetSource(market) == "Upstox";
                    var standby = TryWarmAsync(market, true, stoppingToken);
                    if (ShouldCheckGroww(onBackup, began))
                    {
                        var primary = TryWarmAsync(market, false, stoppingToken);
                        await Task.WhenAll(standby, primary);
                        var ready = onBackup && await primary && source.IsReady(market, "Groww") &&
                            source.GetSource(market) == "Upstox";
                        var backupHealthy = await standby;
                        if (recovery.Observe(ready, clock.GetUtcNow(), backupHealthy) &&
                            (!backupHealthy || nifty?.CanReturnToPrimary(market) != false))
                        {
                            await source.UsePrimaryAsync(market, stoppingToken);
                            Switched(logger, market, "Groww");
                            recovery.Reset();
                        }
                    }
                    else
                    {
                        await standby;
                        recovery.Reset();
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error) { PreparationFailed(logger, market, error.GetType().Name); }
            await Task.Delay(NextProbe(market, began, clock.GetUtcNow()), clock, stoppingToken);
        }
    }

    // The active route can change after the final probe. Keep both routes
    // eligible at the boundary, without extending readiness or forcing failback.
    internal static bool ShouldCheckGroww(bool onBackup, DateTimeOffset began) =>
        onBackup || began.Second >= 45;

    // Run four bounded checks per minute, not a 15s sleep *after* each
    // several-second request chain. Stagger the two markets and start the
    // last check 12-13s before close, within the existing 15s readiness TTL.
    internal static TimeSpan NextProbe(string market, DateTimeOffset began, DateTimeOffset now)
    {
        var next = NiftyClosedMinuteRefresh.CloseAt(now).AddSeconds(market == "NIFTY" ? 2 : 3);
        var earliest = began.AddSeconds(12);
        if (earliest > now.AddSeconds(15)) earliest = now.AddSeconds(15);
        while (next < earliest || next < now.AddMilliseconds(100)) next = next.AddSeconds(15);
        return next - now;
    }

    private async Task<bool> TryWarmAsync(string market, bool useBackup, CancellationToken stoppingToken)
    {
        var provider = useBackup ? "Upstox" : "Groww";
        var began = clock.GetTimestamp();
        var stage = "Prepare";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            if (useBackup) await backup.PrepareAsync(timeout.Token);
            await WarmAsync(market, useBackup, timeout.Token, name => stage = name);
            source.RecordProbe(market, provider, "Ready", null, began);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            source.RecordProbe(market, provider, stage, error.GetType().Name, began);
            PreparationFailed(logger, market + "/" + provider + "/" + stage, error.GetType().Name);
            return false;
        }
    }

    internal async Task WarmAsync(string market, bool useBackup, CancellationToken token, Action<string>? stage = null)
    {
        stage?.Invoke("Instruments");
        var now = clock.GetUtcNow();
        var local = now.ToOffset(TimeSpan.FromHours(5.5));
        var day = DateOnly.FromDateTime(local.DateTime);
        var exchange = market == "SENSEX" ? "BSE" : "NSE";
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var index = await db.Instruments.AsNoTracking().SingleOrDefaultAsync(x => x.Exchange == exchange &&
            x.Type == InstrumentType.Index && x.TradingSymbol == market && x.IsActive, token);
        var future = market == "SENSEX" ? null : await db.Instruments.AsNoTracking().Where(x => x.Exchange == exchange &&
            x.Type == InstrumentType.Future && x.TradingSymbol.StartsWith(market) && x.ExpiryDate >= day && x.IsActive)
            .OrderBy(x => x.ExpiryDate).FirstOrDefaultAsync(token);
        if (index?.GrowwSymbol is null || market != "SENSEX" && future?.GrowwSymbol is null)
            throw new InvalidDataException("Paper index/futures identity is unavailable.");
        var session = new DateTimeOffset(local.Date.AddHours(9).AddMinutes(15), local.Offset).ToUniversalTime();
        var provider = useBackup ? "Upstox" : "Groww";
        var close = NiftyClosedMinuteRefresh.CloseAt(now);
        var currentPair = market == "NIFTY" && nifty != null;
        decimal cashPrice = 0;
        foreach (var instrument in future is null ? new[] { index } : new[] { index, future })
        {
            var segment = instrument.Type == InstrumentType.Index ? "CASH" : "FNO";
            stage?.Invoke(segment + "History");
            var start = historyWindow.Start(market, provider, segment, instrument.Id, session, now);
            var request = new GrowwHistoricalCandleRequest(exchange, segment,
                instrument.GrowwSymbol!, start, now, "1minute");
            var history = useBackup ? await backup.GetHistoryAsync(request, token) : await primary.GetHistoricalCandlesAsync(request, token);
            if (history.Source != (useBackup ? "Upstox" : "Groww") || history.IntervalInMinutes != 1)
                throw new InvalidDataException("Unexpected paper history provider or interval.");
            if (market == "NIFTY" && instrument == future)
                history = NiftyClosedMinuteRefresh.PublishedFutures(history);
            await new GrowwHistoricalCandleImporter(db).ImportAsync(instrument, history, now, token);
            historyWindow.Saved(market, provider, segment, instrument.Id, session, now, start, history);
            var published = history.Candles.Any(x =>
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(x.SourceTimestamp) == close.AddMinutes(-1));
            if (published && instrument == future) nifty?.For(provider).NoteCommit(close, instrument.Id);
            currentPair = currentPair && published;
            if (currentPair && instrument == index) nifty!.CashCommitted(provider, close);
            if (currentPair && instrument == future) nifty!.Stored(provider, close);
            if (market == "SENSEX" && instrument == index && nifty != null &&
                history.Candles.Any(x => GrowwHistoricalCandleImporter.ParseIndiaTimestamp(x.SourceTimestamp) == close.AddMinutes(-1)))
                nifty.SensexStored(provider, close);
            if (local.TimeOfDay >= new TimeSpan(9, 17, 0) && !history.Candles.Any(x =>
                GrowwHistoricalCandleImporter.ParseIndiaTimestamp(x.SourceTimestamp) is var at &&
                at.AddMinutes(1) <= now && now - at.AddMinutes(1) <= TimeSpan.FromSeconds(90)))
                throw new InvalidDataException("Paper recovery is awaiting current native candles.");
            stage?.Invoke(segment + "Quote");
            var quoteRequest = new GrowwQuoteRequest(exchange, instrument.Type == InstrumentType.Index ? "CASH" : "FNO", instrument.TradingSymbol);
            var quote = useBackup ? await backup.GetQuoteAsync(quoteRequest, token) : await primary.GetQuoteAsync(quoteRequest, token);
            var received = clock.GetUtcNow();
            var observed = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds) ?? quote.ObservedAtUtc ?? received;
            if (quote.LastPrice <= 0 || observed > received || received - observed > TimeSpan.FromSeconds(30))
                throw new InvalidDataException("Paper recovery quote is stale.");
            if (instrument == index && quote.Source == provider) cashPrice = quote.LastPrice;
            if (source.GetSource(market) != quote.Source)
                await scope.ServiceProvider.GetRequiredService<MarketDataProcessor>().ProcessAsync(
                    normalizer.Normalize(instrument.Id, quote, received), token, aggregateCandles: false);
        }
        if (!useBackup)
        {
            stage?.Invoke("OpenContracts");
            var code = market.ToLowerInvariant();
            var contracts = await db.MarketPaperPositions.AsNoTracking().Where(x => x.Market == code && x.Status == "Active")
                .Select(x => x.ExecutionInstrumentId).Distinct().ToArrayAsync(token);
            // Nifty's original paper ledger is separate from MarketPaperPositions.
            // Include its open contracts rather than validating only a fresh ATM pair.
            if (scope.ServiceProvider.GetService<PaperBrokerGateway>() is { } paperBroker)
                contracts = contracts.Concat((await paperBroker.GetPositionsAsync(token))
                    .Where(x => x.Quantity > 0).Select(x => x.InstrumentId)).Distinct().ToArray();
            var active = await db.Instruments.AsNoTracking().Where(x => contracts.Contains(x.Id) &&
                x.Exchange == exchange && x.TradingSymbol.StartsWith(market)).ToListAsync(token);
            if (active.Count == 0)
            {
                stage?.Invoke("OptionIdentities");
                var expiry = await db.Instruments.AsNoTracking().Where(x => x.Exchange == exchange && x.IsActive &&
                    x.TradingSymbol.StartsWith(market) && x.Type == InstrumentType.CallOption && x.ExpiryDate > day)
                    .OrderBy(x => x.ExpiryDate).Select(x => x.ExpiryDate).FirstOrDefaultAsync(token);
                if (expiry is null) throw new InvalidDataException("Recovery option expiry unavailable.");
                active = await ProbeContractsAsync(db, exchange, market, expiry.Value, cashPrice, token);
                if (active.Count == 0)
                {
                    stage?.Invoke("OptionChain");
                    active = await ChainContractsAsync(expiry.Value);
                }
            }
            async Task<List<Instrument>> ChainContractsAsync(DateOnly expiry)
            {
                var chain = await primary.GetOptionChainAsync(new(exchange, market, expiry), token);
                var nearest = chain.Strikes.Where(x => x.Call is not null && x.Put is not null)
                    .MinBy(x => Math.Abs(x.StrikePrice - chain.UnderlyingLastPrice));
                if (nearest is null) throw new InvalidDataException("Recovery option chain unavailable.");
                var symbols = new[] { nearest.Call!.TradingSymbol, nearest.Put!.TradingSymbol };
                var matched = await db.Instruments.AsNoTracking().Where(x => x.Exchange == exchange && symbols.Contains(x.TradingSymbol)).ToListAsync(token);
                if (matched.Count != 2) throw new InvalidDataException("Recovery contract identities unavailable.");
                return matched;
            }
            stage?.Invoke("OptionBooks");
            foreach (var contract in active)
            {
                var quote = await primary.GetQuoteAsync(new(exchange, "FNO", contract.TradingSymbol), token);
                var at = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds);
                if (quote.Source != provider || at is null || at > clock.GetUtcNow() || clock.GetUtcNow() - at > TimeSpan.FromSeconds(30) ||
                    quote.BidPrice is not > 0 || quote.OfferPrice < quote.BidPrice || quote.OfferPrice is null ||
                    quote.BidQuantity is not > 0 || quote.OfferQuantity is not > 0)
                    throw new InvalidDataException("Recovery derivative book is missing or stale.");
            }
        }
        source.RecordReady(market, useBackup ? "Upstox" : "Groww");
    }

    // Readiness needs two fresh Groww books, not Greeks for the entire chain.
    // Locate the nearest dated pair in the same master as the trading lane.
    // Fall back to the broker's chain on ambiguous or incomplete identities.
    internal static async Task<List<Instrument>> ProbeContractsAsync(TradingDbContext db,
        string exchange, string market, DateOnly expiry, decimal spot, CancellationToken token)
    {
        if (spot <= 0) return [];
        var rows = await db.Instruments.AsNoTracking().Where(x => x.Exchange == exchange && x.IsActive &&
            x.ExpiryDate == expiry && x.Segment == InstrumentSegment.FuturesAndOptions &&
            x.TradingSymbol.StartsWith(market) && x.StrikePrice > 0 &&
            (x.Type == InstrumentType.CallOption || x.Type == InstrumentType.PutOption))
            .OrderBy(x => Math.Abs(x.StrikePrice!.Value - spot)).ThenBy(x => x.StrikePrice)
            .Take(3).ToListAsync(token);
        if (rows.Count < 2 || rows[0].StrikePrice != rows[1].StrikePrice ||
            rows.Count == 3 && rows[2].StrikePrice == rows[0].StrikePrice ||
            rows[0].Type == rows[1].Type || rows[0].LotSize != rows[1].LotSize ||
            rows[0].ExchangeToken == rows[1].ExchangeToken) return [];
        var pair = rows.GetRange(0, 2);
        return pair.All(x => x.TradingSymbol.Length > market.Length &&
            char.IsAsciiDigit(x.TradingSymbol[market.Length]) &&
            x.TradingSymbol.EndsWith(x.Type == InstrumentType.CallOption ? "CE" : "PE", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(x.ExchangeToken) && !string.IsNullOrWhiteSpace(x.GrowwSymbol) &&
            x.LotSize > 0 && x.TickSize > 0) ? pair : [];
    }

    [LoggerMessage(LogLevel.Warning, "Paper backup preparation will retry for {market} ({failureType}).")]
    private static partial void PreparationFailed(ILogger logger, string market, string failureType);
    [LoggerMessage(LogLevel.Information, "Paper data for {market} switched to verified {provider}; position state retained.")]
    private static partial void Switched(ILogger logger, string market, string provider);
}

internal sealed class PaperProviderRecovery
{
    private DateTimeOffset? firstHealthy;
    public bool Observe(bool healthy, DateTimeOffset now, bool backupHealthy)
    {
        if (!healthy) { Reset(); return false; }
        firstHealthy ??= now;
        return !backupHealthy || now - firstHealthy >= TimeSpan.FromSeconds(15);
    }
    public void Reset() => firstHealthy = null;
}
