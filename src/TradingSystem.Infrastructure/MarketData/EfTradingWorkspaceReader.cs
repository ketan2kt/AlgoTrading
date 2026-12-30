using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Text.Json;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Broker.Groww;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Persistence;
using TradingSystem.Infrastructure.SystemStatus;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed class EfTradingWorkspaceReader(
    TradingDbContext dbContext,
    LiveNiftyFeedState feedState,
    MultiMarketFeedState multiFeedState,
    IOptions<LiveNiftyOptions> liveOptions,
    IOptions<MarketDataOptions> marketDataOptions,
    IOptions<TradingModeOptions> tradingMode,
    IPaperAutomationReader paperAutomation,
    IOperationalAutomationReportReader operationalReportReader,
    TimeProvider timeProvider, WorkspaceChartCache? chartCache = null,
    PaperDataSource? paperDataSource = null,
    WorkspaceHolidayCalendar? holidayCalendar = null, StrategyRadar? radar = null) : ITradingWorkspaceReader
{
    private static readonly TimeZoneInfo IndiaTimeZone = FindIndiaTimeZone();
    private const int MaximumWorkspaceRequestCount = 7_000;

    public async Task<TradingWorkspaceSnapshot> GetNiftyAsync(
        int candleCount,
        CancellationToken cancellationToken) =>
        await GetAsync("nifty", candleCount, cancellationToken);

    public async Task<TradingWorkspaceSnapshot> GetAsync(
        string market,
        int candleCount,
        CancellationToken cancellationToken)
    {
        var options = liveOptions.Value;
        var dataSource = paperDataSource?.GetSource(market) ?? "Groww";
        var definition = TradingMarketCatalog.Get(market);
        // The live engines keep their smaller configured working window, while an
        // explicit workspace request may load enough one-minute bars for seven
        // complete exchange sessions. Keeping these limits separate avoids making
        // every background polling cycle read the full chart history.
        candleCount = Math.Clamp(candleCount, 30, MaximumWorkspaceRequestCount);
        var now = timeProvider.GetUtcNow();
        var indiaNow = TimeZoneInfo.ConvertTime(now, IndiaTimeZone);
        var sessionDate = DateOnly.FromDateTime(indiaNow.Date);
        var instrumentQuery = ScopeInstrumentQuery(dbContext.Instruments.AsNoTracking(), definition);
        var instrument = definition.InstrumentType == InstrumentType.Index
            ? await instrumentQuery.FirstOrDefaultAsync(value => value.TradingSymbol == definition.UnderlyingSymbol,
                cancellationToken)
            : await instrumentQuery.Where(value => value.TradingSymbol.StartsWith(definition.UnderlyingSymbol) &&
                                                   value.ExpiryDate >= sessionDate)
                .OrderBy(value => value.ExpiryDate).ThenBy(value => value.TradingSymbol)
                .FirstOrDefaultAsync(cancellationToken);
        var feedMarket = TradingMarketCatalog.FeedCode(market);
        var state = feedMarket == "nifty"
            ? feedState.GetSnapshot(TimeSpan.FromSeconds(marketDataOptions.Value.MaximumAgeSeconds))
            : multiFeedState.GetSnapshot(feedMarket, TimeSpan.FromSeconds(marketDataOptions.Value.MaximumAgeSeconds));
        var localDate = indiaNow.Date;
        var sessionStartUtc = new DateTimeOffset(
            localDate.Year, localDate.Month, localDate.Day, definition.SessionStart.Hour, definition.SessionStart.Minute, 0,
            IndiaTimeZone.GetUtcOffset(localDate)).ToUniversalTime();
        var sessionEndUtc = new DateTimeOffset(
            localDate.Year, localDate.Month, localDate.Day, definition.SessionEnd.Hour, definition.SessionEnd.Minute, 59,
            IndiaTimeZone.GetUtcOffset(localDate)).ToUniversalTime();

        if (instrument is null)
        {
            return Empty("InstrumentUnavailable", $"Synchronise the Groww {definition.DisplayName} instrument before enabling the feed.");
        }

        // Read enough rows to survive stale weekend/after-hours candles without allowing
        // those invalid observations to displace the latest real exchange sessions.
        const int maximumDiscardedNonSessionMinutes = 2 * 24 * 60;
        var closed = await dbContext.Candles.AsNoTracking()
            .Where(value => value.InstrumentId == instrument.Id &&
                            value.IntervalSeconds == marketDataOptions.Value.CandleIntervalSeconds &&
                            value.Source == dataSource &&
                            value.OpenTimeUtc >= sessionStartUtc.AddDays(-14) &&
                            value.OpenTimeUtc < sessionEndUtc)
            .OrderByDescending(value => value.OpenTimeUtc)
            .Take(candleCount + maximumDiscardedNonSessionMinutes)
            .OrderBy(value => value.OpenTimeUtc)
            .Select(value => new WorkspaceCandle(
                value.OpenTimeUtc, value.IntervalSeconds, value.Open, value.High, value.Low,
                value.Close, value.Volume, true))
            .ToListAsync(cancellationToken);
        var holidays = definition.InstrumentType == InstrumentType.Index && holidayCalendar is not null
            ? await holidayCalendar.ClosedDatesAsync(definition.Exchange.ToString(), sessionDate.AddDays(-14),
                sessionDate, cancellationToken)
            : [];
        closed = closed
            .Where(value => IsTradableSessionTimestamp(
                value.OpenTimeUtc, definition.SessionStart, definition.SessionEnd) &&
                !holidays.Contains(DateOnly.FromDateTime(value.OpenTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).DateTime)))
            .ToList();
        var previousSessionClose = WorkspacePreviousClosePolicy.Read(closed, sessionDate, definition.SessionEnd, holidays);
        closed = closed.TakeLast(candleCount).ToList();
        var displayedSessionDates = closed
            .Select(value => DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTime(value.OpenTimeUtc, IndiaTimeZone).Date))
            .Distinct()
            .OrderByDescending(value => value)
            .Take(7)
            .ToHashSet();
        closed = closed.Where(value => displayedSessionDates.Contains(DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTime(value.OpenTimeUtc, IndiaTimeZone).Date))).ToList();

        var interval = marketDataOptions.Value.CandleIntervalSeconds;
        var currentBucket = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() -
                                                               now.ToUnixTimeSeconds() % interval);
        var observations = IsTradableSessionTimestamp(now, definition.SessionStart, definition.SessionEnd)
            ? await dbContext.MarketObservations.AsNoTracking()
                .Where(value => value.InstrumentId == instrument.Id &&
                                value.Source == dataSource &&
                                value.SourceTimestampUtc >= currentBucket)
                .OrderBy(value => value.SourceTimestampUtc)
                .ToListAsync(cancellationToken)
            : [];
        if (observations.Count > 0)
        {
            closed.Add(new WorkspaceCandle(
                currentBucket,
                interval,
                observations[0].Price,
                observations.Max(value => value.Price),
                observations.Min(value => value.Price),
                observations[^1].Price,
                observations.Sum(value => value.VolumeDelta),
                false));
        }

        var volumeInstrument = definition.InstrumentType == InstrumentType.Future ? instrument :
            await dbContext.Instruments.AsNoTracking()
            .Where(value => value.Exchange == definition.Exchange && value.Type == InstrumentType.Future &&
                            value.TradingSymbol.StartsWith(definition.ExecutionUnderlying) && value.IsActive &&
                            value.ExpiryDate >= sessionDate)
            .OrderBy(value => value.ExpiryDate)
            .ThenBy(value => value.TradingSymbol)
            .FirstOrDefaultAsync(cancellationToken);
        var futuresCandles = volumeInstrument is null
            ? []
            : await dbContext.Candles.AsNoTracking()
                .Where(value => value.InstrumentId == volumeInstrument.Id &&
                                value.IntervalSeconds == interval && value.Source == dataSource &&
                                value.OpenTimeUtc >= sessionStartUtc.AddDays(-7) &&
                                value.OpenTimeUtc < sessionEndUtc)
                .OrderBy(value => value.OpenTimeUtc)
                .Select(value => new WorkspaceCandle(value.OpenTimeUtc, value.IntervalSeconds,
                    value.Open, value.High, value.Low, value.Close, value.Volume, true))
                .ToListAsync(cancellationToken);
        if (displayedSessionDates.Count > 0)
            futuresCandles = futuresCandles.Where(value =>
                    IsTradableSessionTimestamp(value.OpenTimeUtc, definition.SessionStart, definition.SessionEnd) &&
                    displayedSessionDates.Contains(DateOnly.FromDateTime(
                        TimeZoneInfo.ConvertTime(value.OpenTimeUtc, IndiaTimeZone).Date)))
                .ToList();
        var futuresVolume = futuresCandles.Select(value =>
            new WorkspaceVolumeBar(value.OpenTimeUtc, value.Volume, value.IsClosed)).ToArray();

        const int workspaceSignalLimit = 30;
        var signalRows = market == TradingMarketCatalog.Nifty.Code
            ? await (from value in dbContext.Signals.AsNoTracking()
            join version in dbContext.StrategyVersions.AsNoTracking()
                on value.StrategyVersionId equals version.Id
            join strategy in dbContext.Strategies.AsNoTracking()
                on version.StrategyId equals strategy.Id
            where value.InstrumentId == instrument.Id &&
                  value.MarketDataTimestampUtc >= sessionStartUtc &&
                  value.MarketDataTimestampUtc < sessionEndUtc
            orderby value.MarketDataTimestampUtc descending
            select new
            {
                value.Id,
                value.Direction,
                value.MarketDataTimestampUtc,
                value.ProposedEntry,
                value.ProposedStopLoss,
                value.ProposedTarget,
                value.ReasonsJson,
                value.Fingerprint,
                value.Status,
                Strategy = strategy.Code + " " + version.Version
            })
            .Take(workspaceSignalLimit)
            .ToListAsync(cancellationToken)
            : [];
        var signalIds = signalRows.Select(value => value.Id).ToArray();
        var risk = await dbContext.RiskDecisions.AsNoTracking()
            .Where(value => signalIds.Contains(value.SignalId))
            .ToDictionaryAsync(value => value.SignalId, cancellationToken);
        var entryReferences = signalIds.Select(value => $"{value:N}-ENTRY").ToArray();
        var displayOrderReferences = signalIds.SelectMany(value => new[]
            { $"{value:N}-ENTRY", $"{value:N}-ADDON", $"{value:N}-PARTIAL", $"{value:N}-EXIT" }).ToArray();
        var brokerEvents = await dbContext.PaperBrokerEvents.AsNoTracking()
            .Where(value => displayOrderReferences.Contains(value.ClientReference) &&
                            (value.EventType == "OrderSubmitted" || value.EventType == "OrderFilled"))
            .OrderByDescending(value => value.Sequence)
            .Select(value => new PaperBrokerEventProjection(
                value.ClientReference, value.EventType, value.PayloadJson, value.OccurredAtUtc))
            .ToListAsync(cancellationToken);
        var orders = brokerEvents
            .Where(value => entryReferences.Contains(value.ClientReference))
            .GroupBy(value => value.ClientReference, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => ParsePaperOrder(group),
                StringComparer.Ordinal);
        // One cumulative filled receipt per order; duplicate journal snapshots
        // must not double-count units. The query is already newest-first.
        var exitOrders = brokerEvents.Where(value => value.EventType == "OrderFilled")
            .GroupBy(value => value.ClientReference)
            .ToDictionary(group => group.Key, group => group.First().PayloadJson);
        var executionInstrumentIds = orders.Values.Where(value => value is not null)
            .Select(value => value!.InstrumentId).Distinct().ToArray();
        var executionInstruments = await dbContext.Instruments.AsNoTracking()
            .Where(value => executionInstrumentIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, cancellationToken);
        var tradeResults = await dbContext.PaperTradeResults.AsNoTracking()
            .Where(value => signalIds.Contains(value.SignalId))
            .ToDictionaryAsync(value => value.SignalId, cancellationToken);
        // Aggregate in PostgreSQL: reading every two-second quote into each workspace
        // refresh would make the chart increasingly slow as the session progresses.
        var sampledExtremes = await dbContext.PaperTradePriceSamples.AsNoTracking()
            .Where(value => signalIds.Contains(value.SignalId))
            .GroupBy(value => value.SignalId)
            .Select(group => new
            {
                SignalId = group.Key,
                MinimumPrice = group.Min(value => value.OptionPrice),
                MaximumPrice = group.Max(value => value.OptionPrice)
            })
            .ToDictionaryAsync(value => value.SignalId, cancellationToken);
        var automation = paperAutomation.GetCurrent();
        var exitLabels = await StopExitLabel.ReadNiftyAsync(dbContext, tradeResults.Values, cancellationToken);
        // A retained, filled final exit is not an open entry if its result was purged.
        var legacyOverlays = signalRows.Where(value => tradeResults.ContainsKey(value.Id) ||
            !exitOrders.ContainsKey($"{value.Id:N}-EXIT")).Select(value =>
        {
            risk.TryGetValue(value.Id, out var decision);
            orders.TryGetValue($"{value.Id:N}-ENTRY", out var order);
            var executionInstrument = order is null ? null :
                executionInstruments.GetValueOrDefault(order.InstrumentId);
            var execution = ParseExecutionDecision(decision?.SnapshotJson);
            var rejectionReasons = ParseRejectionReasons(decision?.ReasonsJson);
            tradeResults.TryGetValue(value.Id, out var result);
            var positionMark = automation.ActivePositionMarks?
                .FirstOrDefault(mark => mark.SignalId == value.Id);
            var isActive = result is null && positionMark is not null;
            sampledExtremes.TryGetValue(value.Id, out var extremes);
            var excursion = CalculateObservedExcursion(
                result?.EntryPrice ?? order?.FillPrice,
                result?.Quantity ?? order?.Quantity ?? decision?.ApprovedQuantity,
                extremes?.MinimumPrice, extremes?.MaximumPrice,
                result?.ExitPrice ?? (isActive ? positionMark!.CurrentPrice : null));
            var lifecycleStatus = result is not null ? FormatExitStatus(result.ExitReason) :
                isActive ? (positionMark!.QuoteAvailable ? "Active" : "Active · quote unavailable") :
                order?.FillPrice is not null ? "Entry filled" : decision is null
                    ? value.Status.ToString()
                    : decision.Approved ? "Risk approved" : "Risk rejected";
            return new WorkspaceTradeOverlay(
                value.Id,
                value.Strategy,
                value.Direction.ToString(),
                value.MarketDataTimestampUtc,
                value.ProposedEntry,
                value.ProposedStopLoss,
                value.ProposedTarget,
                order?.FillPrice is not null ? "Filled" : decision is null
                    ? value.Status.ToString()
                    : decision.Approved ? "RiskApproved" : "RiskRejected",
                result?.Quantity ?? order?.Quantity ?? decision?.ApprovedQuantity,
                result?.EntryPrice ?? order?.FillPrice,
                executionInstrument?.TradingSymbol ?? execution.TradingSymbol,
                executionInstrument?.Type.ToString() ?? execution.InstrumentType,
                executionInstrument?.ExpiryDate ?? execution.ExpiryDate,
                executionInstrument?.StrikePrice ?? execution.StrikePrice,
                executionInstrument?.LotSize ?? execution.LotSize,
                execution.MaximumLots,
                execution.ProposedEntry,
                execution.ProposedEntry is { } proposedEntry && execution.StopLoss is { } proposedStop &&
                (executionInstrument?.LotSize ?? execution.LotSize) is { } executionLotSize
                    ? Math.Abs(proposedEntry - proposedStop) * executionLotSize
                    : null,
                execution.StopLoss,
                execution.Target,
                execution.RiskAmount,
                execution.CapitalExposure,
                rejectionReasons,
                lifecycleStatus,
                isActive ? positionMark!.CurrentPrice : result?.ExitPrice,
                result?.ExitPrice,
                result?.RealisedPnl,
                isActive ? positionMark!.UnrealisedPnl : null,
                order?.FillTimeUtc,
                result?.ClosedAtUtc,
                excursion.MaximumProfit,
                excursion.MaximumLoss,
                ExitDisplayLabel: exitLabels.GetValueOrDefault(value.Id),
                StrategyPremiumStop: automation.ActiveSignalId == value.Id ? automation.StopLoss : null,
                SetupId: value.Fingerprint.Split(':')[0],
                EntryEvidence: ReadEvidence(value.ReasonsJson, "supporting"),
                EntryConfidence: result is not null || order?.FillPrice is not null
                    ? EntryConfidence.Read(decision?.SnapshotJson, fromProposal: true) : null,
                GrossRealisedPnl: result?.GrossPnl,
                RealisedCosts: result?.EstimatedCosts,
                ExitBreakdown: result is null ? null : WorkspaceExitBreakdownBuilder.Build(
                    result.Quantity, result.EntryPrice, result.GrossPnl, Direction.Buy,
                    new[] { (Suffix: "PARTIAL", Kind: "Partial"), (Suffix: "EXIT", Kind: "Final") }
                        .Select(leg => exitOrders.TryGetValue($"{value.Id:N}-{leg.Suffix}", out var payload)
                            ? WorkspaceExitBreakdownBuilder.FromJournal(leg.Kind, payload) : null)
                        .OfType<WorkspaceExitFill>()),
                OpenPnlEstimate: isActive && positionMark!.QuoteAvailable
                    // The thesis can be Sell (PE), but Nifty buys both option types.
                    ? WorkspaceOpenPnl.FromJournal(value.Id, Direction.Buy, positionMark.CurrentPrice, exitOrders)
                    : null,
                PositionAtUtc: brokerEvents.Where(e => e.EventType == "OrderFilled" &&
                    e.ClientReference.StartsWith(value.Id.ToString("N"), StringComparison.Ordinal))
                    .Select(e => e.OccurredAtUtc).DefaultIfEmpty(value.MarketDataTimestampUtc).Max());
        }).ToArray();
        var positionHistoryStartUtc = PositionHistoryStartUtc(definition, sessionStartUtc);
        var marketPositionRows = await dbContext.MarketPaperPositions.AsNoTracking()
            .Where(value => value.Market == definition.Code && value.OpenedAtUtc >= positionHistoryStartUtc &&
                            value.OpenedAtUtc < sessionEndUtc)
            .OrderByDescending(value => value.OpenedAtUtc).ToListAsync(cancellationToken);
        var marketExecutionIds = marketPositionRows.Select(value => value.ExecutionInstrumentId).Distinct().ToArray();
        var marketExecutionInstruments = await dbContext.Instruments.AsNoTracking()
            .Where(value => marketExecutionIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
        var marketOverlays = marketPositionRows.Select(value =>
        {
            marketExecutionInstruments.TryGetValue(value.ExecutionInstrumentId, out var execution);
            var isActive = value.Status == "Active";
            var underlyingPrice = closed.LastOrDefault()?.Close ?? value.EntryPrice;
            return new WorkspaceTradeOverlay(value.Id, value.Strategy, value.Direction.ToString(),
                value.OpenedAtUtc, underlyingPrice, underlyingPrice, underlyingPrice,
                isActive ? "Filled" : "Closed", value.Quantity, value.EntryPrice,
                execution?.TradingSymbol ?? definition.ExecutionUnderlying,
                execution?.Type.ToString() ?? definition.InstrumentType.ToString(), execution?.ExpiryDate,
                execution?.StrikePrice, execution?.LotSize,
                execution is { LotSize: > 0 } ? value.Quantity / execution.LotSize : null,
                value.EntryPrice, execution is null ? null :
                    Math.Abs(value.EntryPrice - value.StopLoss) * execution.LotSize,
                value.StopLoss, value.Target, Math.Abs(value.EntryPrice - value.StopLoss) * value.Quantity,
                value.EntryPrice * value.Quantity, [], value.Status, value.CurrentPrice,
                isActive ? null : value.CurrentPrice, isActive ? null : value.RealisedPnl,
                isActive ? value.CurrentPnlAt(value.CurrentPrice) : null,
                value.OpenedAtUtc, value.ClosedAtUtc,
                value.MaximumFavourablePnl is { } peak && value.ExcursionSampleCount > 1
                    ? Math.Max(0m, peak) : null,
                value.MaximumAdversePnl is { } trough && value.ExcursionSampleCount > 1
                    ? Math.Max(0m, -trough) : null,
                StrategyPremiumStop: isActive ? value.StopLoss : null,
                GrossRealisedPnl: isActive ? null : value.RealisedPnl + value.CostsPaid,
                RealisedCosts: isActive ? null : value.CostsPaid,
                ExitBreakdown: isActive ? null : WorkspaceExitBreakdownBuilder.FromPosition(value),
                OpenPnlEstimate: isActive && definition.InstrumentType == InstrumentType.Index
                    ? WorkspaceOpenPnl.FromPosition(value, definition.Exchange) : null,
                PositionAtUtc: value.UpdatedAtUtc, ExitDisplayLabel: StopExitLabel.ForPosition(value),
                EntryConfidence: EntryConfidence.Read(value.EntryConfidenceJson));
        }).ToArray();
        var overlays = market == "nifty"
            ? legacyOverlays.Concat(marketOverlays.Where(value =>
                IncludeNiftyMarketPosition(value.Strategy)))
                .OrderByDescending(value => value.SignalTimeUtc).ToArray()
            : marketOverlays;
        var activeIds = overlays.Where(x => x.EntryTimeUtc.HasValue && !x.ExitTimeUtc.HasValue && x.FillPrice.HasValue)
            .Select(x => x.SignalId).ToArray();
        if (activeIds.Length > 0)
        {
            var legacyIds = legacyOverlays.Select(x => x.SignalId).Intersect(activeIds).ToHashSet();
            var outcomes = legacyIds.Select(id => $"LiveProtectionDesired:{id:N}").ToArray();
            var stops = outcomes.Length == 0 ? new Dictionary<string, string>() : await dbContext.MarketStrategyAudits.AsNoTracking()
                .Where(a => a.Market == market && outcomes.Contains(a.Outcome) && a.CandleTimeUtc >= sessionStartUtc)
                .GroupBy(a => a.Outcome).Select(g => g.OrderByDescending(a => a.CandleTimeUtc).First())
                .ToDictionaryAsync(a => a.Outcome, a => a.ReasonsJson, cancellationToken);
            var brokerStops = await dbContext.LiveExecutionIntents.AsNoTracking()
                .Where(i => activeIds.Contains(i.SourceId) && i.Status == "Protected" && i.FilledQuantity > 0 &&
                    i.ProtectionId != null && i.ProtectedAtUtc != null && i.LastError == null &&
                    (i.SourceType == "MARKET_POSITION" || i.SourceType == "NIFTY"))
                .ToDictionaryAsync(i => new { i.SourceType, i.SourceId }, i => i.StopLoss, cancellationToken);
            var marketReasons = new Dictionary<Guid, string[]>();
            if (activeIds.Any(id => !legacyIds.Contains(id)))
            {
                var entries = await dbContext.MarketStrategyAudits.AsNoTracking().Where(a =>
                    a.Market == market && a.Outcome == "PaperPositionOpened" &&
                    a.CandleTimeUtc >= positionHistoryStartUtc && a.CandleTimeUtc < sessionEndUtc)
                    .Select(a => a.ReasonsJson).ToListAsync(cancellationToken);
                foreach (var json in entries)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("positionId", out var id) &&
                            id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var sourceId) &&
                            activeIds.Contains(sourceId))
                            marketReasons[sourceId] = ReadEvidence(json, "reasons");
                    }
                    catch (JsonException) { /* Older audit formats need not have structured evidence. */ }
                }
            }
            overlays = overlays.Select(row => !activeIds.Contains(row.SignalId) ? row : row with
            {
                StrategyPremiumStop = stops.TryGetValue($"LiveProtectionDesired:{row.SignalId:N}", out var json) &&
                    AutomaticLiveExecutionService.TryReadDesiredStop(json, out var stop) ? stop : row.StrategyPremiumStop,
                BrokerAcknowledgedStop = brokerStops.TryGetValue(new { SourceType = legacyIds.Contains(row.SignalId)
                    ? "NIFTY" : "MARKET_POSITION", SourceId = row.SignalId }, out var acknowledged) ? acknowledged : null,
                EntryEvidence = marketReasons.GetValueOrDefault(row.SignalId) ?? row.EntryEvidence
            }).ToArray();
        }
        if (market != "nifty")
        {
            var todaysPositions = marketPositionRows.Where(value => value.OpenedAtUtc >= sessionStartUtc &&
                                                                    value.OpenedAtUtc < sessionEndUtc).ToArray();
            var activePosition = todaysPositions.FirstOrDefault(value => value.Status == "Active");
            automation = new PaperAutomationSnapshot(state.IsFresh ? "Scanning" : "DataUnavailable",
                state.IsFresh, state.IsFresh ? $"{definition.DisplayName} paper engine is scanning completed candles."
                    : state.Message ?? "Live data is unavailable.", now, 0, 0m, 0m,
                activePosition?.Id, activePosition?.Direction.ToString(), activePosition?.Quantity,
                activePosition?.EntryPrice, activePosition?.StopLoss, activePosition?.Target,
                ActiveExecutionInstrument(activePosition)?.TradingSymbol ??
                    (activePosition is null ? null : definition.ExecutionUnderlying),
                ActiveExecutionInstrument(activePosition)?.Type.ToString() ??
                    (activePosition is null ? null : definition.InstrumentType.ToString()),
                ActiveExecutionInstrument(activePosition)?.ExpiryDate,
                ActiveExecutionInstrument(activePosition)?.StrikePrice,
                ActiveExecutionInstrument(activePosition)?.LotSize,
                [new("feed", $"{definition.DisplayName} live feed", state.IsFresh,
                    state.IsFresh ? "Current quote available" : state.Message ?? "Waiting for live quote")],
                activePosition?.CurrentPrice,
                todaysPositions.Where(value => value.Status == "Active").Select(value => new PaperPositionMark(
                    value.Id, value.CurrentPrice, value.CurrentPrice,
                    value.CurrentPnlAt(value.CurrentPrice) - value.RealisedPnl, value.UpdatedAtUtc, false)).ToArray());

            Instrument? ActiveExecutionInstrument(MarketPaperPosition? position) =>
                position is not null && marketExecutionInstruments.TryGetValue(position.ExecutionInstrumentId,
                    out var resolved) ? resolved : null;
        }
        // Presentation totals include every displayed specialty leg. Do not mutate
        // the regular engine's risk/entry state or add the same legacy trade twice.
        automation = IncludeSessionPositionTotals(automation, market, marketPositionRows, sessionStartUtc, sessionEndUtc);

        var evaluationRows = market == TradingMarketCatalog.Nifty.Code
            ? await dbContext.StrategyEvaluations.AsNoTracking()
            .Where(value => value.InstrumentId == instrument.Id &&
                            value.CandleTimeUtc >= sessionStartUtc &&
                            value.CandleTimeUtc < sessionEndUtc)
            .OrderByDescending(value => value.CandleTimeUtc)
            .Take(40)
            .ToListAsync(cancellationToken)
            : [];
        var legacyEvaluations = evaluationRows.Select(value => new WorkspaceStrategyEvaluation(
            value.Id,
            value.CandleTimeUtc,
            $"{value.StrategyCode} {value.StrategyVersion}",
            value.Outcome,
            value.CurrentPrice,
            value.OpeningRangeHigh,
            value.OpeningRangeLow,
            value.Vwap,
            value.FastEma,
            value.SlowEma,
            value.AtrPercent,
            value.RelativeFuturesVolume,
            value.Regime.ToString(),
            value.RegimeBias?.ToString(),
            value.RegimeConfidence,
            ParseRejectionReasons(value.FailedConditionsJson),
            value.SignalId,
            value.OptionSymbol,
            value.OptionType,
            value.OptionExpiry,
            value.OptionStrike,
            value.OptionPremium,
            value.SignalId is { } signalId && tradeResults.TryGetValue(signalId, out var result)
                ? result.RealisedPnl : null,
            value.ShadowStructureState,
            value.ShadowTrendQuality,
            value.ShadowWouldPermit,
            ParseRejectionReasons(value.ShadowEvidenceJson))).ToArray();
        var marketAudits = market == "nifty" ? [] : await dbContext.MarketStrategyAudits.AsNoTracking()
            .Where(value => value.Market == definition.Code && value.CandleTimeUtc >= sessionStartUtc &&
                            value.CandleTimeUtc < sessionEndUtc &&
                            !value.Outcome.StartsWith("PositionSample:") &&
                            !value.Outcome.StartsWith("TrailingStop:") &&
                            !value.Outcome.StartsWith("LiveExecution:") &&
                            !value.Outcome.StartsWith("LiveEntryDecision:") &&
                            !value.Outcome.StartsWith("LiveParityMissed:") &&
                            !value.Outcome.StartsWith("LiveParityException:") &&
                            !value.Outcome.StartsWith("PostExit"))
            .OrderByDescending(value => value.CandleTimeUtc).Take(40).ToListAsync(cancellationToken);
        var evaluations = market == "nifty" ? legacyEvaluations : marketAudits.Select(value =>
        {
            var telemetry = WorkspaceTelemetryCalculator.At(closed, futuresCandles,
                value.CandleTimeUtc, sessionStartUtc);
            return new WorkspaceStrategyEvaluation(value.Id, value.CandleTimeUtc,
                market.EndsWith("-scalp", StringComparison.Ordinal) ? "ScalpLab 1.0.0" :
                    "Multi-market momentum breakout 1.0.0", value.Outcome,
                telemetry.CurrentPrice, telemetry.OpeningRangeHigh, telemetry.OpeningRangeLow,
                telemetry.Vwap, telemetry.FastEma, telemetry.SlowEma, telemetry.AtrPercent,
                telemetry.RelativeFuturesVolume, "MarketStructure", null, value.Confidence,
                ParseRejectionReasons(value.ReasonsJson), null, null, null, null, null, null,
                null, null, null, null, []);
        }).ToArray();

        WorkspaceEngineRead? engineRead = null;
        if (market == "nifty")
        {
            var latest = legacyEvaluations.OrderByDescending(e => e.CandleTimeUtc)
                .ThenByDescending(e => e.Outcome == "PaperPositionOpened").ThenBy(e => e.EvaluationId).FirstOrDefault();
            if (latest is not null)
            {
                var source = latest.SignalId is {} id ? signalRows.FirstOrDefault(s => s.Id == id) : null;
                var reason = latest.FailedConditions.Count > 0 ? latest.FailedConditions[0] :
                    ReadEvidence(source?.ReasonsJson, "supporting").FirstOrDefault();
                engineRead = new(latest.CandleTimeUtc, latest.Outcome, reason,
                    ReadIndexConfirmation(source?.ReasonsJson));
            }
        }
        else
        {
            var latest = await dbContext.MarketStrategyAudits.AsNoTracking().Where(a =>
                    a.Market == market && a.CandleTimeUtc >= sessionStartUtc && a.CandleTimeUtc < sessionEndUtc &&
                    (a.Outcome.EndsWith("Rejected") || a.Outcome == "NoSignal" || a.Outcome == "PaperPositionOpened" ||
                     a.Outcome == "DataIncomplete" || a.Outcome == "InstrumentUnavailable" || a.Outcome == "QuoteUnavailable"))
                .OrderByDescending(a => a.CandleTimeUtc).ThenByDescending(a => a.Outcome == "PaperPositionOpened")
                .ThenBy(a => a.Id).Select(a => new { a.CandleTimeUtc, a.Outcome, a.ReasonsJson }).FirstOrDefaultAsync(cancellationToken);
            if (latest is not null) engineRead = new(latest.CandleTimeUtc, latest.Outcome,
                ReadEvidence(latest.ReasonsJson, "reasons").FirstOrDefault(), ReadIndexConfirmation(latest.ReasonsJson));
        }

        var message = !options.Enabled
            ? $"Live {definition.DisplayName} ingestion is disabled by server configuration."
            : state.Message;
        var researchJson = await dbContext.MarketStrategyAudits.AsNoTracking()
            .Where(value => value.Market == market &&
                            value.Outcome == DailyResearchPipelineV2Service.Outcome)
            .OrderByDescending(value => value.CandleTimeUtc)
            .Select(value => value.ReasonsJson)
            .FirstOrDefaultAsync(cancellationToken);
        DailyResearchPipelineReportV2? research = null;
        if (!string.IsNullOrWhiteSpace(researchJson))
        {
            try { research = JsonSerializer.Deserialize<DailyResearchPipelineReportV2>(researchJson); }
            catch (JsonException) { }
        }
        var operationalReports = await operationalReportReader.GetLatestAsync(
            sessionDate, definition.Code, cancellationToken);
        // Ledger-only header total: never use the live automation total, which
        // includes realised partials on positions that are still open. Query the
        // whole day independently of the chart/signal display limit.
        var dayStart = new DateTimeOffset(localDate, IndiaTimeZone.GetUtcOffset(localDate)).ToUniversalTime();
        var completedTradePnl = await ReadCompletedPnlAsync(dbContext, market, instrument.Id,
            sessionDate, dayStart, dayStart.AddDays(1), cancellationToken);
        var loadOlderEntries = candleCount == MaximumWorkspaceRequestCount;
        // Keep older trades out of the session trade list, alerts and totals. Load
        // only small entry receipts with the explicit extended candle request.
        // Also recover Nifty entries pushed out by the live signal display limit.
        var chartEntries = definition.ExecuteOptions && closed.Count > 0 &&
            (loadOlderEntries || signalRows.Count == workspaceSignalLimit)
            ? await ReadClosedChartEntriesAsync(definition, instrument.Id,
                loadOlderEntries ? closed[0].OpenTimeUtc : sessionStartUtc,
                sessionEndUtc, loadOlderEntries ? [] : overlays.Where(row => row.EntryTimeUtc.HasValue && row.FillPrice > 0)
                    .Select(row => row.SignalId).ToArray(), loadOlderEntries, cancellationToken)
            : null;
        var snapshot = new TradingWorkspaceSnapshot(
            instrument.TradingSymbol,
            definition.Exchange,
            $"{interval / 60}m",
            tradingMode.Value.Mode.ToString(),
            state.Status,
            options.Enabled && state.Status == "Connected",
            state.IsFresh,
            state.LastMarketTimestampUtc,
            now,
            message,
            closed,
            overlays,
            evaluations,
            automation,
            futuresVolume,
            research,
            operationalReports,
            definition.Code, engineRead, previousSessionClose, chartEntries,
            PaperMarketDataSource: dataSource, CompletedTradePnl: completedTradePnl,
            StrategyRadar: radar?.Read(market, now, previousSessionClose));
        return chartCache?.Apply(snapshot) ?? snapshot;

        TradingWorkspaceSnapshot Empty(string status, string detail) => WithChart(new(
            definition.UnderlyingSymbol,
            definition.Exchange,
            $"{marketDataOptions.Value.CandleIntervalSeconds / 60}m",
            tradingMode.Value.Mode.ToString(),
            status,
            false,
            false,
            state.LastMarketTimestampUtc,
            now,
            detail,
            [],
            [],
            [],
            market == TradingMarketCatalog.Nifty.Code
                ? paperAutomation.GetCurrent()
                : CreateUnavailableAutomation(definition, status, detail, now),
            MarketCode: definition.Code));
        TradingWorkspaceSnapshot WithChart(TradingWorkspaceSnapshot value) => chartCache?.Apply(value) ?? value;
    }

    private async Task<IReadOnlyList<WorkspaceChartEntry>> ReadClosedChartEntriesAsync(
        TradingMarketDefinition definition, Guid underlyingId, DateTimeOffset fromUtc, DateTimeOffset endUtc,
        Guid[] displayedIds, bool includeOlderPositions, CancellationToken cancellationToken)
    {
        var entries = new List<WorkspaceChartEntry>();
        var isNifty = definition.Code == TradingMarketCatalog.Nifty.Code;
        if (includeOlderPositions)
        {
            var positions = await (from position in dbContext.MarketPaperPositions.AsNoTracking()
                join contract in dbContext.Instruments.AsNoTracking() on position.ExecutionInstrumentId equals contract.Id
                where position.Market == definition.Code && position.OpenedAtUtc >= fromUtc &&
                      position.OpenedAtUtc < endUtc && position.ClosedAtUtc != null &&
                      !displayedIds.Contains(position.Id) &&
                      (contract.Type == InstrumentType.CallOption || contract.Type == InstrumentType.PutOption) &&
                      (!isNifty || position.Strategy.StartsWith("Hero Zero|") || position.Strategy.StartsWith("Expansion Pair|"))
                select new { position.Id, position.OpenedAtUtc, contract.TradingSymbol, contract.Type, position.EntryPrice,
                    position.ClosedAtUtc, position.CurrentPrice })
                .ToListAsync(cancellationToken);
            entries.AddRange(positions.Select(row => new WorkspaceChartEntry(row.Id, row.OpenedAtUtc,
                row.TradingSymbol, row.Type == InstrumentType.CallOption ? "CE" : "PE", row.EntryPrice,
                row.ClosedAtUtc, row.CurrentPrice)));
        }

        if (!isNifty) return entries;

        var results = await (from result in dbContext.PaperTradeResults.AsNoTracking()
            join signal in dbContext.Signals.AsNoTracking() on result.SignalId equals signal.Id
            join contract in dbContext.Instruments.AsNoTracking() on result.InstrumentId equals contract.Id
            where signal.InstrumentId == underlyingId && result.ClosedAtUtc >= fromUtc && result.ClosedAtUtc < endUtc &&
                  !displayedIds.Contains(result.SignalId) &&
                  (contract.Type == InstrumentType.CallOption || contract.Type == InstrumentType.PutOption)
            select new { result.SignalId, result.TradingSymbol, contract.Type, result.EntryPrice,
                result.ClosedAtUtc, result.ExitPrice })
            .ToListAsync(cancellationToken);
        if (results.Count == 0) return entries;

        // A signal timestamp is not a fill timestamp. Use the same execution-ledger
        // then paper-journal precedence as Daily Analysis, without its signal fallback.
        var references = results.Select(row => $"{row.SignalId:N}-ENTRY").ToArray();
        var fillTimes = await (from order in dbContext.Orders.AsNoTracking()
            join fill in dbContext.Trades.AsNoTracking() on order.Id equals fill.OrderId
            where order.Mode == TradingMode.Paper && references.Contains(order.ClientReference)
            group fill by order.ClientReference into fills
            select new { Reference = fills.Key, At = fills.Min(fill => fill.ExecutedAtUtc) })
            .ToDictionaryAsync(row => row.Reference, row => row.At, cancellationToken);
        var missing = references.Where(reference => !fillTimes.ContainsKey(reference)).ToArray();
        if (missing.Length > 0)
        {
            var receipts = await EfDailyTradingDiagnosticsReader.JournalEntryFills(
                dbContext.PaperBrokerEvents.AsNoTracking(), missing).ToListAsync(cancellationToken);
            foreach (var receipt in receipts) fillTimes.TryAdd(receipt.ClientReference, receipt.At);
        }
        foreach (var row in results)
        {
            if (fillTimes.TryGetValue($"{row.SignalId:N}-ENTRY", out var at) && at >= fromUtc && at < endUtc)
                entries.Add(new(row.SignalId, at, row.TradingSymbol,
                    row.Type == InstrumentType.CallOption ? "CE" : "PE", row.EntryPrice,
                    row.ClosedAtUtc, row.ExitPrice));
        }
        return entries;
    }

    internal static PaperAutomationSnapshot CreateUnavailableAutomation(
        TradingMarketDefinition definition,
        string status,
        string detail,
        DateTimeOffset observedAtUtc) => new(
            status,
            false,
            detail,
            observedAtUtc,
            0,
            0m,
            0m,
            null,
            null,
            null,
            null,
            null,
            null,
            ReadinessChecks:
            [
                new PaperReadinessCheck("feed", $"{definition.DisplayName} live feed", false, detail)
            ],
            ActivePositionMarks: []);

    internal static string FormatExitStatus(string exitReason) => exitReason switch
    {
        "StopLoss" => "SL hit",
        "Target" => "Target hit",
        "ForcedIntradayExit" => "Time exit",
        "EmergencyKillSwitch" => "Emergency exit",
        "UnderlyingTrendInvalidated" => "Trend reversal exit",
        "ManualExit" => "Manual exit",
        "FailedSetup" => "Failed setup exit",
        _ => "Closed"
    };

    internal static DateTimeOffset PositionHistoryStartUtc(
        TradingMarketDefinition definition,
        DateTimeOffset sessionStartUtc) => sessionStartUtc;

    internal static async Task<WorkspaceCompletedPnl> ReadCompletedPnlAsync(TradingDbContext db,
        string market, Guid underlyingId, DateOnly day, DateTimeOffset start, DateTimeOffset end,
        CancellationToken token)
    {
        var positions = CompletedPositionRows(db.MarketPaperPositions.AsNoTracking(), market, start, end);
        var totals = await positions.GroupBy(_ => 1)
            .Select(g => new { Net = g.Sum(p => p.RealisedPnl), Count = g.Count() }).SingleOrDefaultAsync(token);
        var net = totals?.Net ?? 0m;
        var count = totals?.Count ?? 0;
        if (market == "nifty")
        {
            var regular = await (from result in db.PaperTradeResults.AsNoTracking()
                join signal in db.Signals.AsNoTracking() on result.SignalId equals signal.Id
                where signal.InstrumentId == underlyingId && result.ClosedAtUtc >= start && result.ClosedAtUtc < end
                select result).GroupBy(_ => 1)
                .Select(g => new { Net = g.Sum(p => p.RealisedPnl), Count = g.Count() }).SingleOrDefaultAsync(token);
            net += regular?.Net ?? 0m;
            count += regular?.Count ?? 0;
        }
        return new(day, net, count);
    }

    internal static IQueryable<MarketPaperPosition> CompletedPositionRows(IQueryable<MarketPaperPosition> rows,
        string market, DateTimeOffset start, DateTimeOffset end) => rows.Where(p => p.Market == market &&
            p.Status != "Active" && p.ClosedAtUtc >= start && p.ClosedAtUtc < end &&
            (market != "nifty" || p.Strategy.StartsWith("Hero Zero|") || p.Strategy.StartsWith("Expansion Pair|")));

    internal static bool IncludeNiftyMarketPosition(string strategy) =>
        strategy.StartsWith("Hero Zero|", StringComparison.Ordinal) ||
        strategy.StartsWith("Expansion Pair|", StringComparison.Ordinal);

    internal static PaperAutomationSnapshot IncludeSessionPositionTotals(PaperAutomationSnapshot automation,
        string market, IEnumerable<MarketPaperPosition> positions, DateTimeOffset start, DateTimeOffset end)
    {
        var rows = positions.Where(value => value.Market == market && value.OpenedAtUtc >= start &&
            value.OpenedAtUtc < end && (market != "nifty" || IncludeNiftyMarketPosition(value.Strategy)))
            .DistinctBy(value => value.Id).ToArray();
        var preserveLegacy = market == "nifty";
        return automation with
        {
            TradesToday = (preserveLegacy ? automation.TradesToday : 0) + rows.Length,
            RealisedPnl = (preserveLegacy ? automation.RealisedPnl : 0m) + rows.Sum(value => value.RealisedPnl),
            // Realised partials already contain paid costs. Only the remaining
            // quantity belongs in unrealised P&L; never count a partial twice.
            UnrealisedPnl = (preserveLegacy ? automation.UnrealisedPnl : 0m) + rows
                .Where(value => value.Status == "Active")
                .Sum(value => value.CurrentPnlAt(value.CurrentPrice) - value.RealisedPnl)
        };
    }

    internal static bool IsTradableSessionTimestamp(
        DateTimeOffset timestampUtc,
        TimeOnly sessionStart,
        TimeOnly sessionEnd)
    {
        var local = TimeZoneInfo.ConvertTime(timestampUtc, IndiaTimeZone);
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;

        var time = TimeOnly.FromDateTime(local.DateTime);
        return sessionStart <= sessionEnd
            ? time >= sessionStart && time <= sessionEnd
            : time >= sessionStart || time <= sessionEnd;
    }

    internal static IQueryable<Instrument> ScopeInstrumentQuery(
        IQueryable<Instrument> instruments,
        TradingMarketDefinition definition) => instruments.Where(value =>
        value.Exchange == definition.Exchange &&
        value.Segment == definition.InstrumentSegment &&
        value.Type == definition.InstrumentType &&
        value.IsActive);

    private static PaperOrderProjection? ParsePaperOrder(IEnumerable<PaperBrokerEventProjection> events)
    {
        Guid? instrumentId = null;
        int? quantity = null;
        decimal? fillPrice = null;
        DateTimeOffset? fillTimeUtc = null;
        foreach (var entry in events)
        {
            using var document = JsonDocument.Parse(entry.PayloadJson);
            var root = document.RootElement;
            if (root.TryGetProperty("instrumentId", out var instrument) &&
                instrument.TryGetGuid(out var parsedInstrument))
                instrumentId = parsedInstrument;
            if (root.TryGetProperty("cumulativeFilledQuantity", out var filledQuantity) &&
                filledQuantity.TryGetInt32(out var parsedQuantity))
                quantity = parsedQuantity;
            if (root.TryGetProperty("averageFillPrice", out var averageFillPrice) &&
                averageFillPrice.TryGetDecimal(out var parsedPrice))
                fillPrice = parsedPrice;
            if (entry.EventType == "OrderFilled") fillTimeUtc = entry.OccurredAtUtc;
        }
        return instrumentId is null ? null : new(instrumentId.Value, quantity, fillPrice, fillTimeUtc);
    }

    private static ExecutionDecisionProjection ParseExecutionDecision(string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return new();
        using var document = JsonDocument.Parse(snapshotJson);
        var root = document.RootElement;
        var stop = root.TryGetProperty("finalStopLoss", out var stopElement) &&
                   stopElement.TryGetDecimal(out var parsedStop) ? parsedStop : (decimal?)null;
        var target = root.TryGetProperty("finalTarget", out var targetElement) &&
                     targetElement.TryGetDecimal(out var parsedTarget) ? parsedTarget : (decimal?)null;
        var riskAmount = root.TryGetProperty("riskAmount", out var riskElement) &&
                         riskElement.TryGetDecimal(out var parsedRisk) ? parsedRisk : (decimal?)null;
        var exposure = root.TryGetProperty("capitalExposure", out var exposureElement) &&
                       exposureElement.TryGetDecimal(out var parsedExposure) ? parsedExposure : (decimal?)null;
        if (!root.TryGetProperty("optionProposal", out var proposal) ||
            proposal.ValueKind != JsonValueKind.Object)
            return new(StopLoss: stop, Target: target, RiskAmount: riskAmount,
                CapitalExposure: exposure);
        return new(
            proposal.TryGetProperty("tradingSymbol", out var symbol) ? symbol.GetString() : null,
            proposal.TryGetProperty("instrumentType", out var type) ? type.GetString() : null,
            proposal.TryGetProperty("expiryDate", out var expiry) &&
            DateOnly.TryParse(expiry.GetString(), out var parsedExpiry) ? parsedExpiry : null,
            proposal.TryGetProperty("strikePrice", out var strike) && strike.TryGetDecimal(out var parsedStrike)
                ? parsedStrike : null,
            proposal.TryGetProperty("lotSize", out var lot) && lot.TryGetInt32(out var parsedLot)
                ? parsedLot : null,
            proposal.TryGetProperty("maximumLots", out var maximumLots) &&
            maximumLots.TryGetInt32(out var parsedMaximumLots) ? parsedMaximumLots : null,
            proposal.TryGetProperty("proposedEntry", out var entry) && entry.TryGetDecimal(out var parsedEntry)
                ? parsedEntry : null,
            stop,
            target,
            riskAmount,
            exposure);
    }

    private static decimal? ReadIndexConfirmation(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("indexConfirmationLevel", out var level) &&
                level.ValueKind == JsonValueKind.Number && level.TryGetDecimal(out var price) && price > 0 ? price : null;
        }
        catch (JsonException) { return null; }
    }

    private static string[] ReadEvidence(string? json, string field)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(field, out root)) return [];
            return root.ValueKind == JsonValueKind.Array ? root.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                .Select(x => x.GetString()!).ToArray() : [];
        }
        catch (JsonException) { return []; }
    }

    internal static string[] ParseRejectionReasons(string? reasonsJson)
    {
        if (string.IsNullOrWhiteSpace(reasonsJson)) return [];
        try
        {
            using var document = JsonDocument.Parse(reasonsJson);
            var root = document.RootElement;
            return root.ValueKind switch
            {
                JsonValueKind.Array => root.EnumerateArray()
                    .Select(value => value.ValueKind == JsonValueKind.String
                        ? value.GetString()
                        : value.GetRawText())
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Select(value => value!)
                    .ToArray(),
                JsonValueKind.Object => root.EnumerateObject()
                    .Select(value => $"{value.Name}: {FormatReasonValue(value.Value)}")
                    .ToArray(),
                JsonValueKind.String => [root.GetString()!],
                JsonValueKind.Null or JsonValueKind.Undefined => [],
                _ => [root.GetRawText()]
            };
        }
        catch (JsonException)
        {
            return [reasonsJson];
        }
    }

    private static string FormatReasonValue(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText();

    internal static (decimal? MaximumProfit, decimal? MaximumLoss) CalculateObservedExcursion(
        decimal? entryPrice, int? quantity, decimal? minimumSamplePrice,
        decimal? maximumSamplePrice, decimal? currentOrExitPrice)
    {
        if (entryPrice is not > 0 || quantity is not > 0 ||
            (minimumSamplePrice is null && maximumSamplePrice is null && currentOrExitPrice is null))
            return (null, null);

        var observedPrices = new[] { entryPrice, minimumSamplePrice, maximumSamplePrice, currentOrExitPrice }
            .Where(price => price is > 0).Select(price => price!.Value);
        // The signal direction describes the underlying thesis (Sell for a PE),
        // while Nifty paper execution buys the option in either direction.
        var observedPnl = observedPrices.Select(price =>
            (price - entryPrice.Value) * quantity.Value);
        return (Math.Max(0m, observedPnl.Max()), Math.Max(0m, -observedPnl.Min()));
    }

    private sealed record PaperBrokerEventProjection(string ClientReference, string EventType,
        string PayloadJson, DateTimeOffset OccurredAtUtc);
    private sealed record PaperOrderProjection(Guid InstrumentId, int? Quantity, decimal? FillPrice,
        DateTimeOffset? FillTimeUtc);
    private sealed record ExecutionDecisionProjection(
        string? TradingSymbol = null,
        string? InstrumentType = null,
        DateOnly? ExpiryDate = null,
        decimal? StrikePrice = null,
        int? LotSize = null,
        int? MaximumLots = null,
        decimal? ProposedEntry = null,
        decimal? StopLoss = null,
        decimal? Target = null,
        decimal? RiskAmount = null,
        decimal? CapitalExposure = null);

    private static TimeZoneInfo FindIndiaTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
        }
    }
}
