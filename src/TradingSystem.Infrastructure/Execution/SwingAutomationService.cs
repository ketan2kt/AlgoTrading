using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;
using TradingSystem.Application.Risk;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// Dedicated swing ledger namespace. No intraday signal, position or policy is changed.
internal sealed class SwingAutomationService(IServiceScopeFactory scopes, SwingScannerBoardService scanner,
    TimeProvider clock, LiveExecutionWakeSignal liveWake, ILogger<SwingAutomationService> logger)
    : BackgroundService, ISwingAutomationReader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string StrategyPrefix = "Swing|";
    private static string StateKey(string market) => "SwingAutomation:" + market;
    private static string ScanKey(string market) => "SwingAutomaticScan:" + market;
    private SwingAutomationSnapshot Empty(string market) => new(market, "Starting", "Automatic swing discovery awaits a working session.", clock.GetUtcNow(), null, null, null, null, null, 0);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        SwingOpportunityScanner.Markets.SelectMany(market => new[] { DiscoveryLoopAsync(market, stoppingToken), ManagementLoopAsync(market, stoppingToken) }));

    private async Task DiscoveryLoopAsync(string market, CancellationToken token)
    {
        SwingSessionScan? session = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (SwingAutomationPolicy.Working(clock.GetUtcNow()))
                {
                    var board = await scanner.ReadAsync(market, token);
                    var now = clock.GetUtcNow();
                    var end = SwingSessionPolicy.LatestClose(now);
                    if (end is null) session = null;
                    else if (SwingSessionPolicy.Fresh(end.Value, now) &&
                        (session?.ClosedAt != end || session.Status is "MissingIndex" or "MissingOptions" or "Unavailable"))
                    {
                        try { session = await scanner.ReadSessionAsync(board, end.Value, token); }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            session = new(end.Value, "Unavailable");
                            LogFailure(logger, market, "SessionDiscovery", ex);
                        }
                    }
                    board = board with { Session = session };
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
                    await SaveJsonAsync(db, ScanKey(market), board, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { LogFailure(logger, market, "Discovery", ex); }
            await Task.Delay(TimeSpan.FromMinutes(1), clock, token);
        }
    }

    private async Task ManagementLoopAsync(string market, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { if (SwingAutomationPolicy.Working(clock.GetUtcNow())) await CycleAsync(market, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { LogFailure(logger, market, "Management", ex); }
            await Task.Delay(TimeSpan.FromSeconds(5), clock, token);
        }
    }

    internal async Task CycleAsync(string market, CancellationToken token)
    {
        if (!SwingAutomationPolicy.Working(clock.GetUtcNow())) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        await db.Database.OpenConnectionAsync(token);
        // Session lock, not a transaction: each state/fill is durable before waking execution.
        // Prevents duplicate paper entries across website instances and rolling restarts.
        await using var mutex = db.Database.GetDbConnection().CreateCommand();
        mutex.CommandText = "SELECT pg_try_advisory_lock(@key)";
        var key = mutex.CreateParameter(); key.ParameterName = "key";
        key.Value = 739200L + Array.IndexOf(SwingOpportunityScanner.Markets.ToArray(), market); mutex.Parameters.Add(key);
        if (await mutex.ExecuteScalarAsync(token) is not true) return;
        var capitalLock = false;
        try
        {
            var state = await ReadJsonAsync<SwingAutomationSnapshot>(db, StateKey(market), token) ?? Empty(market);
            var board = await ReadJsonAsync<SwingScannerBoard>(db, ScanKey(market), token);
            var now = clock.GetUtcNow(); var india = SwingAutomationPolicy.India(now);
            var today = DateOnly.FromDateTime(india.DateTime);
            state = state with { CheckedAt = now, Scan = board };
            var ledger = SwingAutomationPolicy.LedgerMarket(market);
            var position = await db.MarketPaperPositions.SingleOrDefaultAsync(x => x.Market == ledger && x.Status == "Active", token);
            var gateway = PaperMarketDataGateway.Resolve(scope.ServiceProvider);
            if (position is not null)
            {
                state = state with { PositionId = position.Id, Pending = null };
                var instrument = await db.Instruments.AsNoTracking().SingleAsync(x => x.Id == position.ExecutionInstrumentId, token);
                var q = await QuoteAsync(gateway, instrument, token);
                now = clock.GetUtcNow();
                if (!SwingAutomationPolicy.Fresh(q, now) || !SwingAutomationPolicy.ExchangeOpen(now))
                { await SaveState("Holding", "Carried position retained; waiting for an open exchange and fresh depth."); return; }
                if (state.LastHeldSession != today) state = state with { LastHeldSession = today, HeldSessions = state.HeldSessions + 1 };
                var enteredDay = DateOnly.FromDateTime(SwingAutomationPolicy.India(position.OpenedAtUtc).DateTime);
                if (board is not null) state = state with { HeldSessions = Math.Max(state.HeldSessions,
                    board.SessionDates.Count(d => d >= enteredDay && d < today) + 1) };
                position.Mark(q.Bid, position.StopLoss, now);
                var reason = state.ExitReason ?? SwingAutomationPolicy.ExitReason(position.StopLoss, position.Target, q.Bid, state.HeldSessions, instrument.ExpiryDate!.Value, now);
                state = state with { ExitReason = reason };
                var fillQuantity = (int)Math.Min(position.RemainingQuantity, q.BidSize / instrument.LotSize * instrument.LotSize);
                if (reason is not null && fillQuantity > 0 && state.LastExitQuoteAt != q.SourceAt)
                {
                    var exit = q.Bid * (1 - SwingAutomationPolicy.Model.Friction);
                    var transactions = new List<PaperOptionTransaction>();
                    if (position.PartialExitQuantity == 0) transactions.Add(new(PaperOptionTransactionSide.Buy, position.EntryPrice, position.Quantity));
                    transactions.Add(new(PaperOptionTransactionSide.Sell, exit, fillQuantity));
                    var costs = PaperTradingCostModel.CalculateOptionCharges(transactions, instrument.Exchange).Total;
                    if (fillQuantity == position.RemainingQuantity) position.Close(exit, costs, reason, now);
                    else position.TakePartial(exit, fillQuantity, costs, now);
                    state = state with { LastExitQuoteAt = q.SourceAt };
                    db.MarketStrategyAudits.Add(new(Guid.NewGuid(), ledger, position.UnderlyingInstrumentId, now, "SwingExitFill", 0,
                        JsonSerializer.Serialize(new { positionId = position.Id, reason, fillQuantity, exit, costs, q.SourceAt, position.RemainingQuantity }, Json)));
                    await SaveState(position.Status == "Active" ? "ExitPending" : "Closed", reason + "; confirmed paper fills and costs saved. Remaining quantity stays scheduled for exit.");
                    liveWake.Notify(); return;
                }
                await SaveState(reason is null ? "Holding" : "ExitPending", reason is null ? "Stop and target monitored automatically; overnight carry retained." : "Exit triggered; waiting for sufficient executable bid quantity.");
                if (reason is not null) liveWake.Notify();
                return;
            }
            state = state with { PositionId = null, HeldSessions = 0, LastHeldSession = null, ExitReason = null, LastExitQuoteAt = null };
            if (!SwingAutomationPolicy.ExchangeOpen(now)) { await SaveState("SessionComplete", "Scanning continues to 15:45; exchange closed for orders."); return; }
            if (board is null || now - board.CheckedAt > TimeSpan.FromMinutes(20) || board.Status is "Stale" or "Unavailable")
            { await SaveState("DataUnavailable", "Automatic discovery is waiting for a current completed-session scan."); return; }
            var opening = india.TimeOfDay <= new TimeSpan(9, 45, 0);
            if (state.Pending is { } previous && (!SwingAutomationPolicy.CurrentPlan(previous.Contract) ||
                previous.LastSession is { } seen && seen != today ||
                (previous.SessionClose is { } bar
                    ? !SwingSessionPolicy.Fresh(bar, now) || board.Session?.ClosedAt != bar
                    : !opening || previous.SignalDate != board.AsOf)))
                state = state with { Pending = null };
            if (opening && state.Pending is null && board.AsOf is { } signalDate && signalDate < today && board.Rows.Count > 0 &&
                SwingAutomationPolicy.CurrentPlan(board.Rows[0]) &&
                state.LastConsumedSignal != signalDate && board.UnderlyingInvalidation is { } invalidation)
            {
                state = state with { LastConsumedSignal = signalDate,
                    Pending = new(signalDate, board.Rows[0], invalidation, null, null, null, 0, null, board.Setup ?? "Swing") };
            }
            if (!opening && state.Pending is null && board.Market == market &&
                board.Session is { Status: "Candidate", Pick: { } pick, Invalidation: { } level, Setup: { } name } scan &&
                SwingSessionPolicy.Fresh(scan.ClosedAt, now) && SwingAutomationPolicy.CurrentPlan(pick) &&
                (state.LastConsumedBar is null || scan.ClosedAt > state.LastConsumedBar))
            {
                state = state with { LastConsumedBar = scan.ClosedAt };
                var start = new DateTimeOffset(india.Date, india.Offset).ToUniversalTime();
                if (await db.MarketPaperPositions.AsNoTracking().AnyAsync(x =>
                    x.Market == ledger && x.ClosedAtUtc >= start, token))
                { await SaveState("Scanning", "A swing closed today; no same-session re-entry."); return; }
                state = state with
                {
                    Pending = new(today, pick, level, pick.EntryReference, scan.ClosedAt, today, 1, null, name)
                        { SessionClose = scan.ClosedAt }
                };
            }
            if (state.Pending is not { } pending)
            {
                var missing = board.Session?.Status is "MissingIndex" or "MissingOptions" or "Unavailable";
                await SaveState(missing ? "DataUnavailable" : "Scanning", missing
                    ? "Session confirmation data missing; waiting for fresh candles."
                    : india.TimeOfDay >= new TimeSpan(15, 0, 0) ? "Swing entries closed for today."
                    : "Checking fresh levels every 15 minutes from 09:45 to 14:45 IST.");
                return;
            }
            if (SwingAutomationPolicy.PendingInvalidated(pending, board.CompletedDays))
            { state = state with { Pending = null }; await SaveState("Cancelled", "Completed daily structure invalidated the pending setup."); return; }
            if (today >= pending.Contract.Expiry) { state = state with { Pending = null }; await SaveState("Cancelled", "Pending contract reached expiry."); return; }
            // Never roll a pending setup into a different strike, date or direction on refresh.
            var tokens = pending.Contract.Contract.Split('|', 2);
            var exchange = market == "SENSEX" ? "BSE" : "NSE";
            var instrumentEntry = tokens.Length == 2 ? await db.Instruments.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Exchange == exchange && x.ExchangeToken == tokens[1] && x.IsActive && x.ExpiryDate == pending.Contract.Expiry &&
                x.StrikePrice == pending.Contract.Strike && x.LotSize == pending.Contract.LotSize, token) : null;
            if (instrumentEntry is null || instrumentEntry.Type != (pending.Contract.Right == "CE" ? InstrumentType.CallOption : InstrumentType.PutOption))
            { await SaveState("InstrumentUnavailable", "Exact contract identity/lot mapping is not ready."); return; }
            var quote = await QuoteAsync(gateway, instrumentEntry, token); now = clock.GetUtcNow();
            if (!SwingAutomationPolicy.Fresh(quote, now)) { await SaveState("DataUnavailable", "Waiting for fresh option price and bid/ask quantities."); return; }
            if (pending.DecisionFloor is { } pendingFloor)
            {
                if (quote.Bid <= pendingFloor)
                { state = state with { Pending = null }; await SaveState("Cancelled", "Original decision stop breached before entry."); return; }
                if (pending.LastSession is { } lastPendingDay && lastPendingDay != today)
                {
                    var history = scope.ServiceProvider.GetRequiredService<ISwingScanDataSource>();
                    foreach (var completedDay in board.SessionDates.Where(d => d >= lastPendingDay && d < today))
                    {
                        var optionDay = await history.ContractDayAsync(pending.Contract.Contract, completedDay, token);
                        if (optionDay is null)
                        { await SaveState("DataUnavailable", "Pending overnight stop path is not verified; no entry submitted."); return; }
                        if (optionDay.Low <= pendingFloor)
                        { state = state with { Pending = null }; await SaveState("Cancelled", "Completed pending session breached the original decision stop."); return; }
                    }
                }
            }
            if (pending.LastSession != today) pending = pending with { LastSession = today, Sessions = pending.Sessions + 1 };
            pending = pending with { Sessions = Math.Max(pending.Sessions, board.SessionDates.Count(d => d > pending.SignalDate && d < today) + 1) };
            if (pending.Reference is null)
            {
                if (pending.Sessions != 1 || SwingAutomationPolicy.India(now).TimeOfDay > new TimeSpan(9, 45, 0))
                { state = state with { Pending = null }; await SaveState("Cancelled", "Timely opening reference was not observed; no late reference reset."); return; }
                pending = pending with { Reference = quote.Last, ReferenceAt = quote.SourceAt,
                    DecisionFloor = pending.Contract.EntryPlan?.PreserveDecisionStop == true ? quote.Last * (1 + SwingAutomationPolicy.Model.Friction) * (1 - SwingAutomationPolicy.Model.StopFraction) : null };
            }
            // A suspended pending plan cannot assume that its stop floor survived an unseen path.
            // Keep the original reference; cancel, rather than re-anchor, after an unobserved interval.
            if (pending.DecisionFloor is not null && pending.LastObservedAt is { } last &&
                DateOnly.FromDateTime(SwingAutomationPolicy.India(last).DateTime) == today && now - last > TimeSpan.FromSeconds(30))
            { state = state with { Pending = null }; await SaveState("Cancelled", "Pending stop path interrupted; original setup retired without a late replacement."); return; }
            pending = pending with { LastObservedAt = now };
            state = state with { Pending = pending };
            if (!SwingAutomationPolicy.DecisionWindow(pending, quote.SourceAt) || !SwingAutomationPolicy.DecisionWindow(pending, now))
            { await SaveState("Pending", "Waiting for a fresh quote within the setup window."); return; }
            var index = await gateway.GetQuoteAsync(new(exchange, "CASH", market), token);
            now = clock.GetUtcNow();
            var indexAt = GrowwQuoteTimestamp.ToUtc(index.LastTradeTimeEpochMilliseconds) ?? index.ObservedAtUtc;
            if (index.LastPrice <= 0 || indexAt is not { } observed || observed > now || now - observed > TimeSpan.FromSeconds(30) ||
                !SwingAutomationPolicy.DecisionWindow(pending, observed) || !SwingAutomationPolicy.Fresh(quote, now))
            { await SaveState("DataUnavailable", "Waiting for a fresh index and option together."); return; }
            if (SwingAutomationPolicy.MultiplierRejection(pending, quote.Ask, index.LastPrice) is { } rejection)
            { state = state with { Pending = null }; await SaveState("Cancelled", rejection); return; }
            if (quote.Ask - quote.Bid > .03m * quote.Ask)
            { await SaveState("Pending", "Waiting for a narrower option spread."); return; }
            var configuredLots = (await scope.ServiceProvider.GetRequiredService<ITradingLotConfigurationService>().GetAsync(token)).ForMarket(SwingAutomationPolicy.DeskMarket(market));
            if (configuredLots <= 0 || instrumentEntry.LotSize <= 0)
            { await SaveState("Blocked", "A positive configured lot count and contract lot size are required."); return; }
            var lots = SwingAutomationPolicy.DepthLimitedLots(configuredLots, instrumentEntry.LotSize, quote.BidSize, quote.AskSize);
            var quantity = checked(lots * instrumentEntry.LotSize);
            var blocked = SwingAutomationPolicy.EntryBlock(pending, quote, quantity, now);
            if (blocked == "Insufficient whole-lot depth" && lots == 0)
            {
                await SaveState("Pending", $"Waiting for one whole lot of two-sided depth: need {instrumentEntry.LotSize} units; bid {quote.BidSize}, ask {quote.AskSize}.");
                return;
            }
            if (blocked is "Pending expired" or "Decision stop breached before entry") state = state with { Pending = null };
            if (blocked is not null) { await SaveState("Pending", blocked); return; }
            if ((await scope.ServiceProvider.GetRequiredService<IPaperKillSwitchService>().GetAsync(token)).Active)
            { await SaveState("Blocked", "Existing kill switch is active; exits remain managed."); return; }
            var underlying = await db.Instruments.AsNoTracking().SingleOrDefaultAsync(x => x.Exchange == exchange && x.Type == InstrumentType.Index &&
                x.TradingSymbol == market && x.IsActive, token);
            if (underlying is null) { await SaveState("InstrumentUnavailable", "Underlying identity is missing."); return; }
            var entry = quote.Ask * (1 + SwingAutomationPolicy.Model.Friction);
            var stop = SwingAutomationPolicy.Stop(entry, pending.DecisionFloor);
            if (stop >= quote.Bid) { await SaveState("Pending", "Current bid is at or below the preserved stop floor."); return; }
            await using (var capitalMutex = db.Database.GetDbConnection().CreateCommand())
            {
                capitalMutex.CommandText = "SELECT pg_try_advisory_lock(739299)";
                capitalLock = await capitalMutex.ExecuteScalarAsync(token) is true;
            }
            if (!capitalLock) { await SaveState("Pending", "Another swing entry is reserving capital; retrying automatically."); return; }
            var risk = scope.ServiceProvider.GetRequiredService<IOptions<PreliminaryRiskOptions>>().Value;
            var settings = scope.ServiceProvider.GetRequiredService<IOptions<AutomatedPaperTradingOptions>>().Value;
            var sessionStart = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), TimeSpan.FromMinutes(330)).ToUniversalTime();
            var swingBook = await db.MarketPaperPositions.AsNoTracking().Where(x => x.Market.StartsWith("swing-") &&
                (x.Status == "Active" || x.ClosedAtUtc >= sessionStart))
                .ToArrayAsync(token);
            var dailyOverride = await scope.ServiceProvider.GetRequiredService<IPaperDailyLossOverrideService>().GetAsync(token);
            var admission = PaperPortfolioRiskPolicy.Evaluate(new(entry, stop, instrumentEntry.LotSize, lots,
                (entry - stop) * quantity, risk.MaximumCapitalExposure,
                swingBook.Where(x => x.Status == "Active").Sum(x => x.EntryPrice * x.RemainingQuantity),
                swingBook.Where(x => x.Status != "Active").Sum(x => x.RealisedPnl),
                swingBook.Where(x => x.Status == "Active").Sum(x => x.CurrentPnlAt(x.CurrentPrice)),
                settings.MaximumDailyLoss, swingBook.Count(x => x.Status == "Active"),
                settings.MaximumConcurrentPositions, false, true, SwingAutomationPolicy.Fresh(quote, clock.GetUtcNow()),
                !settings.EnforceDailyLossLimit || dailyOverride.Active));
            if (!admission.Approved) { await SaveState("Blocked", string.Join(" ", admission.RejectionReasons)); return; }
            quantity = admission.ApprovedQuantity;
            var admittedAt = clock.GetUtcNow();
            if (!SwingAutomationPolicy.DecisionWindow(pending, admittedAt) || admittedAt - observed > TimeSpan.FromSeconds(30) ||
                !SwingAutomationPolicy.Fresh(quote, admittedAt))
            { await SaveState("Pending", "Quotes or entry window expired during risk checks."); return; }
            position = new MarketPaperPosition(Guid.NewGuid(), ledger, underlying.Id, instrumentEntry.Id,
                StrategyPrefix + pending.Setup, Direction.Buy, quantity, entry, stop, entry * SwingAutomationPolicy.Model.TargetMultiple, now)
            {
                EntryConfidenceJson = EntryConfidenceReview.Swing(SwingAutomationPolicy.DeskMarket(market), admittedAt, pending, quote,
                    entry, stop, entry * SwingAutomationPolicy.Model.TargetMultiple, quantity).ToJson()
            };
            db.MarketPaperPositions.Add(position);
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), ledger, underlying.Id, now, "SwingEntryAdmitted", 0,
                JsonSerializer.Serialize(new { pending, quote, index.LastPrice, indexAt, configuredLots, depthLimitedLots = lots, quantity, entry, stop,
                    model = SwingAutomationPolicy.Model, capitalCeiling = risk.MaximumCapitalExposure }, Json)));
            state = state with { Pending = null, PositionId = position.Id, LastHeldSession = today, HeldSessions = 1 };
            var admittedLots = quantity / instrumentEntry.LotSize;
            var sizingDetail = admittedLots < configuredLots
                ? $"Sized to {admittedLots} of {configuredLots} configured lots after depth and existing risk checks. "
                : "Full configured swing size admitted. ";
            await SaveState("Holding", sizingDetail + "Executable ask plus modeled friction; existing risk checks and live routing remain in force.");
            liveWake.Notify();
            liveWake.Observe(new(position.Id, market, "Swing", instrumentEntry.TradingSymbol, quantity,
                entry, admittedAt, admittedAt));

            Task SaveState(string status, string detail) => SaveJsonAsync(db, StateKey(market), state with { Status = status, Detail = detail, CheckedAt = clock.GetUtcNow() }, token);
        }
        finally
        {
            if (capitalLock && db.Database.GetDbConnection().State == ConnectionState.Open)
            {
                await using var release = db.Database.GetDbConnection().CreateCommand();
                release.CommandText = "SELECT pg_advisory_unlock(739299)";
                await release.ExecuteScalarAsync(CancellationToken.None);
            }
            mutex.CommandText = "SELECT pg_advisory_unlock(@key)";
            if (db.Database.GetDbConnection().State == ConnectionState.Open) await mutex.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    private static async Task<SwingExecutableQuote> QuoteAsync(IGrowwReadOnlyGateway gateway, Instrument instrument, CancellationToken token)
    {
        var q = await gateway.GetQuoteAsync(new(instrument.Exchange, "FNO", instrument.TradingSymbol), token);
        return new(q.LastPrice, q.BidPrice ?? 0, q.OfferPrice ?? 0, q.BidQuantity ?? 0, q.OfferQuantity ?? 0,
            GrowwQuoteTimestamp.ToUtc(q.LastTradeTimeEpochMilliseconds) ?? q.ObservedAtUtc ?? DateTimeOffset.MinValue);
    }
    public Task<IReadOnlyList<SwingAutomationView>> ReadAllAsync(CancellationToken token) =>
        ReadLedgersAsync(SwingOpportunityScanner.Markets, token);

    public async Task<SwingAutomationView> ReadAsync(string market, CancellationToken token) =>
        (await ReadLedgersAsync([market], token)).Single();

    private async Task<IReadOnlyList<SwingAutomationView>> ReadLedgersAsync(IReadOnlyList<string> markets, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var keys = markets.Select(StateKey).ToArray();
        var states = await db.ApplicationSettings.AsNoTracking()
            .Where(x => x.Mode == TradingMode.Paper && keys.Contains(x.Key))
            .Select(x => new { x.Key, x.ValueJson }).ToDictionaryAsync(x => x.Key, x => x.ValueJson, token);
        // One bounded database read per data set, never a broker request per tab.
        // Apply the history limit separately so a busy ledger cannot hide another market.
        var positions = await markets.Select(SwingAutomationPolicy.LedgerMarket)
            .Select(ledger => db.MarketPaperPositions.AsNoTracking().Where(x => x.Market == ledger)
                .OrderByDescending(x => x.Status == "Active").ThenByDescending(x => x.OpenedAtUtc).Take(100))
            .Aggregate((left, right) => left.Concat(right)).ToArrayAsync(token);
        var ids = positions.Select(x => x.Id).ToArray();
        var instrumentIds = positions.Select(x => x.ExecutionInstrumentId).Distinct().ToArray();
        var instruments = await db.Instruments.AsNoTracking().Where(x => instrumentIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, token);
        var live = (await db.LiveExecutionIntents.AsNoTracking().Where(x => x.SourceType == "MARKET_POSITION" && ids.Contains(x.SourceId))
            .Select(x => new { x.SourceId, x.Status, x.ExecutionBroker, x.LastError }).ToArrayAsync(token)).ToLookup(x => x.SourceId);

        return markets.Select(market =>
        {
            var ledger = SwingAutomationPolicy.LedgerMarket(market);
            var state = Empty(market);
            if (states.TryGetValue(StateKey(market), out var json))
            {
                try
                {
                    var saved = JsonSerializer.Deserialize<SwingAutomationSnapshot>(json, Json);
                    if (saved?.Market == market) state = saved;
                }
                catch (JsonException)
                {
                    state = state with { Status = "Unavailable", Detail = "Saved scan unreadable. Showing ledger only." };
                }
            }
            return new SwingAutomationView(state, positions.Where(p => p.Market == ledger)
                .OrderByDescending(p => p.OpenedAtUtc).Select(Position).ToArray());
        }).ToArray();

        SwingAutomationPosition Position(MarketPaperPosition p)
        {
            var l = live[p.Id].SingleOrDefault();
            var instrument = instruments[p.ExecutionInstrumentId];
            var estimate = new List<PaperOptionTransaction>();
            if (p.Status == "Active")
            {
                if (p.PartialExitQuantity == 0) estimate.Add(new(PaperOptionTransactionSide.Buy, p.EntryPrice, p.Quantity));
                estimate.Add(new(PaperOptionTransactionSide.Sell, p.CurrentPrice, p.RemainingQuantity));
            }
            var futureCosts = PaperTradingCostModel.CalculateOptionCharges(estimate, instrument.Exchange).Total;
            var costs = p.CostsPaid + futureCosts;
            return new SwingAutomationPosition(p.Id, instrument.TradingSymbol, p.Status, p.Quantity, p.EntryPrice, p.CurrentPrice,
                p.StopLoss, p.Target, p.Status == "Active" ? p.CurrentPnlAt(p.CurrentPrice) - futureCosts : p.RealisedPnl, costs,
                p.OpenedAtUtc, p.ClosedAtUtc, l?.Status, l?.ExecutionBroker, l?.LastError) {
                    EntryConfidence = EntryConfidence.Read(p.EntryConfidenceJson),
                    RemainingQuantity = p.RemainingQuantity, Strike = instrument.StrikePrice, Expiry = instrument.ExpiryDate,
                    Peak = p.MaximumFavourablePnl, AdverseLoss = -p.MaximumAdversePnl,
                    AverageExit = p.ClosedAtUtc is not null && p.Quantity > 0
                        ? p.EntryPrice + (p.RealisedPnl + p.CostsPaid) / p.Quantity : null
                };
        }
    }
    internal static async Task<bool> ExitRequestedAsync(TradingDbContext db, LiveExecutionIntent intent, CancellationToken token)
    {
        var market = intent.Market.Replace("-", "", StringComparison.Ordinal);
        var state = await ReadJsonAsync<SwingAutomationSnapshot>(db, StateKey(market), token);
        return state?.PositionId == intent.SourceId && state.ExitReason is not null;
    }
    private static async Task<T?> ReadJsonAsync<T>(TradingDbContext db, string key, CancellationToken token) where T : class
    {
        var json = await db.ApplicationSettings.AsNoTracking().Where(x => x.Mode == TradingMode.Paper && x.Key == key).Select(x => x.ValueJson).SingleOrDefaultAsync(token);
        return json is null ? null : JsonSerializer.Deserialize<T>(json, Json);
    }
    private async Task SaveJsonAsync<T>(TradingDbContext db, string key, T value, CancellationToken token)
    {
        var saved = await db.ApplicationSettings.SingleOrDefaultAsync(x => x.Mode == TradingMode.Paper && x.Key == key, token);
        var json = JsonSerializer.Serialize(value, Json);
        if (saved is null) db.ApplicationSettings.Add(new ApplicationSetting(Guid.NewGuid(), TradingMode.Paper, key, json, clock.GetUtcNow()));
        else saved.ChangeValue(json, clock.GetUtcNow());
        await db.SaveChangesAsync(token);
    }
    private static readonly Action<ILogger, string, string, Exception?> LogFailure = LoggerMessage.Define<string, string>(LogLevel.Error,
        new EventId(7392, "SwingAutomationFailure"), "Swing {Market} {Phase} cycle failed; durable state retained.");
}
