using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record HistoricalReplayOpenPosition(string Symbol, string Strategy,
    DateTimeOffset EntryAtUtc, decimal EntryPrice, decimal LatestPrice,
    int Quantity, decimal StopPrice, decimal TargetPrice)
{
    public int OriginalQuantity { get; init; }
    public decimal InitialStopPrice { get; init; }
    public decimal InitialTargetPrice { get; init; }
    public Direction? UnderlyingDirection { get; init; }
    public MarketRegime? SignalRegime { get; init; }
    public DateTimeOffset DecisionAtUtc { get; init; }
    public DateOnly? ContractExpiryDate { get; init; }
    public decimal SignalConfidence { get; init; }
    public int? LotSize { get; init; }
    public int AddOnQuantity { get; init; }
    public int BaseQuantity { get; init; }
    public decimal HighestObservedPrice { get; init; }
    public decimal HighestDecisionPrice { get; init; }
}

// Exit-only auditing starts from a known ledger fill, not a fabricated quote.
// Subsequent marks, partials, stops, liquidity checks and costs use the normal engine.
public sealed record HistoricalReplayRecordedEntry(HistoricalReplayCandidate Candidate,
    DateTimeOffset FilledAtUtc, decimal Price);

public sealed record HistoricalReplayPortfolioFrame(HistoricalReplayFrame Market,
    HistoricalReplayOpenPosition? OpenPosition,
    IReadOnlyList<HistoricalReplayFill> ClosedTrades)
{
    public HistoricalReplayControlState Controls { get; init; } = HistoricalReplayControlState.Empty;
    // OpenPosition is the legacy first-position view. New portfolio-aware
    // policies must inspect the complete, symbol-ordered collection.
    public IReadOnlyList<HistoricalReplayOpenPosition> OpenPositions { get; init; } = [];
    public IReadOnlyList<HistoricalReplayFill> CompletedFills { get; init; } = [];
    // Market-specific policy projections retain the all-market portfolio for
    // shared-capital and correlated-exposure checks.
    public IReadOnlyList<HistoricalReplayOpenPosition> PortfolioOpenPositions
        { get; init; } = [];
    public IReadOnlyList<HistoricalReplayFill> PortfolioClosedTrades
        { get; init; } = [];
    public HistoricalOptionChainFrame? LatestOptionChain { get; init; }
    public HistoricalOptionChainFrame? PreviousOptionChain { get; init; }
    public IReadOnlyDictionary<string, HistoricalOptionChainFrame>
        LatestOptionChainsByUnderlying { get; init; } =
            new Dictionary<string, HistoricalOptionChainFrame>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, HistoricalOptionChainFrame>
        PreviousOptionChainsByUnderlying { get; init; } =
            new Dictionary<string, HistoricalOptionChainFrame>(StringComparer.Ordinal);
}

public sealed record HistoricalOptionChainFrame(DateTimeOffset AvailableAtUtc,
    DateTimeOffset SourceTimestampUtc, DateOnly ExpiryDate,
    IReadOnlyList<OptionOpenInterestStrike> Strikes)
{
    public string UnderlyingSymbol { get; init; } = string.Empty;
}

public sealed record HistoricalReplayStopUpdate(string Symbol,
    DateTimeOffset DecidedAtUtc, decimal NewStopPrice)
{
    public bool RecomputedFromInitialRisk { get; init; }
}

public sealed record HistoricalReplayPartialExit(string Symbol,
    DateTimeOffset DecidedAtUtc, int Quantity, string Reason)
{
    // Paper can request odd option units. A broker cannot execute them as a
    // complete lot, so the historical outcome must not be certified.
    public bool NonExecutablePaperQuantity { get; init; }
}

// A same-contract winner add-on is a separate buy order, admitted from an
// as-of frame and priced only by a subsequent fresh option quote.
public sealed record HistoricalReplayAddOn(string Symbol,
    DateTimeOffset DecidedAtUtc, int Quantity,
    decimal MaximumAdditionalRisk, string Reason);

// A voluntary policy exit is decided only from the as-of frame. The runner
// models its fill on a subsequent quote, never at the decision's own mark.
public sealed record HistoricalReplayExitRequest(string Symbol,
    DateTimeOffset DecidedAtUtc, string Reason);

// Unlike a candidate-only policy, this policy sees earlier *simulated* fills.
// It can therefore apply the same cooldown, re-entry and position state to
// both versions being compared, instead of reading the original run's trades.
public interface IHistoricalReplayPortfolioPolicy
{
    string CodeVersion { get; }
    // An adapter that shares only selected production gates must never be
    // treated as a full-policy replay, even when its market data is complete.
    bool ProductionPolicyParityVerified => false;
    string? ObservedInputClockVersion => null;
    // Canonical non-secret settings/contract-selection manifest. A code version
    // alone cannot distinguish two runs with different policy configuration.
    string ConfigurationManifest => string.Empty;
    IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame);
    // Optional as-of stop decisions. The offline runner never loosens a stop
    // and requires a later quote to fill an exit triggered by this update.
    IReadOnlyList<HistoricalReplayStopUpdate> EvaluateStopUpdates(
        HistoricalReplayPortfolioFrame frame) => [];
    // Research-only reduction request, filled at the next fresh quote. The
    // remaining long option retains its protective stop and time deadline.
    IReadOnlyList<HistoricalReplayPartialExit> EvaluatePartialExits(
        HistoricalReplayPortfolioFrame frame) => [];
    IReadOnlyList<HistoricalReplayAddOn> EvaluateAddOns(
        HistoricalReplayPortfolioFrame frame) => [];
    IReadOnlyList<HistoricalReplayExitRequest> EvaluateExits(
        HistoricalReplayPortfolioFrame frame) => [];
    // Production may keep a confirmed directional runner beyond its original
    // target. This decision is made from the same as-of evidence as an exit.
    bool ShouldExtendTarget(HistoricalReplayPortfolioFrame frame,
        HistoricalReplayOpenPosition position) => false;
    HistoricalReplayCandidate? AssessDeferredEntry(
        HistoricalReplayPortfolioFrame frame,
        HistoricalReplayCandidate pending,
        HistoricalReplayQuote optionQuote) =>
        throw new InvalidOperationException(
            "The replay policy does not implement deferred option-quote admission.");
}

public static class HistoricalPortfolioReplay
{
    public const string EngineVersion = "portfolio-replay-v17-paper-acquisition-parity";
    private static readonly TimeSpan MaximumQuoteAge = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaximumBookAge = TimeSpan.FromSeconds(30);

    public static HistoricalReplayResult Run(
        IReadOnlyList<HistoricalReplayBar> sourceBars,
        IReadOnlyList<HistoricalReplayQuote> sourceQuotes,
        IHistoricalReplayPortfolioPolicy policy,
        HistoricalReplayParameters parameters,
        DateTimeOffset sessionStartUtc,
        DateTimeOffset sessionEndUtc,
        IReadOnlyList<HistoricalOptionChainFrame>? sourceChains = null,
        string exchangeCode = "NSE",
        IReadOnlyDictionary<string, string>? contractExchanges = null,
        IReadOnlyList<HistoricalReplayControlEvent>? sourceControls = null,
        Action<HistoricalReplayEntryEvidence>? entryEvidence = null,
        HistoricalReplayTiming? timing = null,
        bool stopOnExecutionUncertainty = false,
        HistoricalReplayRecordedEntry? recordedEntry = null,
        IReadOnlyList<HistoricalObservedEvaluation>? observedEvaluations = null,
        bool observedPaperExecution = false,
        Func<string, bool>? counterfactualMarket = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceBars);
        ArgumentNullException.ThrowIfNull(sourceQuotes);
        ArgumentNullException.ThrowIfNull(policy);
        parameters.Validate();
        observedPaperExecution |= parameters.ObservedPaperExecution;
        if (counterfactualMarket is not null && !observedPaperExecution)
            throw new ArgumentException("Anchored replacement quotes require observed paper execution.", nameof(counterfactualMarket));
        var observed = observedEvaluations?.OrderBy(x => x.AvailableAtUtc).ThenBy(x => x.Market, StringComparer.Ordinal)
            .ThenBy(x => x.Engine, StringComparer.Ordinal).ToArray();
        if (observed is not null && policy.ObservedInputClockVersion != HistoricalObservedEvaluation.ClockVersion)
            throw new InvalidOperationException("This archived policy build does not support observed input clocks; no final-bar fallback was used.");
        if (observed is not null && (observed.Length == 0 || sourceBars.Count != 0))
            throw new ArgumentException("Observed replay requires nonempty clock snapshots and no separate final-bar array.", nameof(observedEvaluations));
        if (observedPaperExecution && (observed is null || parameters.EntrySlippagePercent != 0m ||
                parameters.ExitSlippagePercent != 0m || parameters.RequireDisplayedFillSize))
            throw new ArgumentException("Observed paper execution requires observed clocks, zero simulated slippage and paper-sized fills.", nameof(observedPaperExecution));
        if (observed is not null && (recordedEntry is not null || observed.Any(x =>
                x.CycleStartedAtUtc > x.AvailableAtUtc || x.AvailableAtUtc < sessionStartUtc || x.AvailableAtUtc > sessionEndUtc ||
                x.Market is not ("NIFTY" or "SENSEX" or "BANKNIFTY") || x.Engine is not ("regular" or "positions") ||
                x.CompletedBars.Any(b => b.AvailableAtUtc > x.AvailableAtUtc || !OwnsMarket(x.Market, b.Symbol)))))
            throw new ArgumentException("Observed evaluations need causal, dated native snapshots and cannot use seeded entries.", nameof(observedEvaluations));
        if (recordedEntry is { } seed && (seed.FilledAtUtc < sessionStartUtc || seed.FilledAtUtc >= sessionEndUtc ||
            seed.Candidate.DecidedAtUtc > seed.FilledAtUtc || seed.Price <= 0m || seed.Candidate.Quantity <= 0 ||
            seed.Candidate.LotSize is not > 0 || seed.Candidate.Quantity % seed.Candidate.LotSize.Value != 0 ||
            seed.Candidate.PlannedStopPrice is not > 0m || seed.Candidate.PlannedStopPrice >= seed.Price ||
            seed.Candidate.PlannedTargetPrice is null || seed.Candidate.PlannedTargetPrice <= seed.Price))
            throw new ArgumentException("A recorded-entry audit requires a valid original fill and risk plan.", nameof(recordedEntry));
        if (exchangeCode is not ("NSE" or "BSE"))
            throw new ArgumentOutOfRangeException(nameof(exchangeCode));
        if (contractExchanges is not null && contractExchanges.Any(value =>
                string.IsNullOrWhiteSpace(value.Key) ||
                value.Value is not ("NSE" or "BSE")))
            throw new ArgumentException(
                "Every replay contract needs a supported exchange.",
                nameof(contractExchanges));
        string ExchangeFor(string symbol) => contractExchanges is null
            ? exchangeCode
            : contractExchanges.TryGetValue(symbol, out var value)
                ? value : throw new InvalidOperationException(
                    $"No exchange was supplied for replay contract {symbol}.");
        if (string.IsNullOrWhiteSpace(policy.CodeVersion) ||
            sessionStartUtc >= sessionEndUtc)
            throw new ArgumentException("A versioned policy and valid session are required.");
        using (timing?.Measure("input-validation"))
        {
            ValidateInputs(sourceBars, sourceQuotes, sourceChains ?? [], cancellationToken);
            if (observed is not null)
                foreach (var tick in observed)
                {
                    if (tick.PolicyAtUtc is { } decisionAt && (decisionAt > tick.AvailableAtUtc || decisionAt < tick.CycleStartedAtUtc) ||
                        tick.ExecutionClocks.Any(x => x.AtUtc > tick.AvailableAtUtc || x.AtUtc < tick.CycleStartedAtUtc ||
                            x.Symbol is null || !OwnsMarket(tick.Market, x.Symbol)))
                        throw new InvalidDataException("Observed semantic clocks are outside their causal phase.");
                    if (tick.EntryRevalidation is { } revalidation && (revalidation.AtUtc > tick.AvailableAtUtc ||
                        revalidation.AtUtc < tick.CycleStartedAtUtc || revalidation.IntervalSeconds is not (60 or 300) ||
                        revalidation.Bars.Any(x => x.OpenTimeUtc.AddSeconds(revalidation.IntervalSeconds) > revalidation.AtUtc)))
                        throw new InvalidDataException("Entry revalidation contains future inputs.");
                    if (new[] { tick.InvalidationClock, tick.ContinuationClock, tick.FailedSetupClock }.OfType<ReplayUnderlyingInputClock>()
                        .Any(x => x.EvaluatedAt < tick.CycleStartedAtUtc || x.EvaluatedAt > tick.AvailableAtUtc))
                        throw new InvalidDataException("A nested policy clock is outside its captured phase.");
                    ValidateInputs(tick.CompletedBars, tick.ObservedQuotes, [], cancellationToken);
                    foreach (var inputs in tick.ExactInputBars.Values)
                    {
                        ValidateInputs(inputs, [], [], cancellationToken);
                        if (inputs.Any(x => x.AvailableAtUtc > tick.AvailableAtUtc || !OwnsMarket(tick.Market, x.Symbol)))
                            throw new InvalidDataException("A phase-specific input is future-dated or belongs to another market.");
                    }
                    if (tick.BankTrailInputs is { } trail && (trail.ObservedAt > tick.AvailableAtUtc ||
                        !OwnsMarket(tick.Market, trail.Symbol) || trail.IntervalSeconds is not (60 or 300) ||
                        trail.StructureBars.Concat(trail.SpotBars).Any(x => x.OpenTimeUtc.AddSeconds(trail.IntervalSeconds) > trail.ObservedAt)))
                        throw new InvalidDataException("Bank trail input identity or causal clock is invalid.");
                }
        }
        var controls = HistoricalReplayControls.Validate(sourceControls ?? []);
        var consumedBook = new Dictionary<(string Symbol, bool Buy), (DateTimeOffset At, long Units)>();
        var backupBooks = new Dictionary<string, HistoricalReplayQuote>(StringComparer.Ordinal);
        DateTimeOffset? BookClock(HistoricalReplayQuote quote) => quote.Source == "GrowwFeedSample" ? quote.DepthSourceAtUtc :
            parameters.AllowObservedBackupBooks && quote.Source == Broker.HistoricalQuoteObservation.UpstoxSnapshot
                ? quote.BackupLiquidityAtUtc ?? quote.AvailableAtUtc : null;
        bool CanFill(HistoricalReplayQuote quote, int units, bool buy)
        {
            if (!parameters.RequireDisplayedFillSize) return true;
            if (!quote.HasExecutableBook() || BookClock(quote) is not { } depthAt || depthAt > quote.AvailableAtUtc ||
                (quote.Source == Broker.HistoricalQuoteObservation.UpstoxSnapshot
                    ? quote.SourceAtUtc is not { } priceAt || priceAt > quote.AvailableAtUtc || quote.AvailableAtUtc - priceAt > MaximumBookAge
                    : quote.AvailableAtUtc - depthAt > MaximumBookAge)) return false;
            var consumed = consumedBook.GetValueOrDefault((quote.Symbol, buy));
            return depthAt >= consumed.At &&
                (buy ? quote.OfferQuantity : quote.BidQuantity) - (depthAt == consumed.At ? consumed.Units : 0) >= units;
        }
        void Consume(HistoricalReplayQuote quote, int units, bool buy)
        {
            if (!parameters.RequireDisplayedFillSize || BookClock(quote) is not { } depthAt) return;
            var key = (quote.Symbol, buy);
            var prior = consumedBook.GetValueOrDefault(key);
            consumedBook[key] = (depthAt, (prior.At == depthAt ? prior.Units : 0) + units);
        }

        var bars = sourceBars.Where(value => value.IntervalSeconds > 0 &&
                value.AvailableAtUtc <= sessionEndUtc)
            .OrderBy(value => value.AvailableAtUtc)
            .ThenBy(value => value.Symbol, StringComparer.Ordinal)
            .ThenBy(value => value.OpenTimeUtc)
            .ThenBy(value => value.IntervalSeconds).ToArray();
        var quotes = HistoricalQuotePaths.Ordered(sourceQuotes).Where(value => value.LastPrice > 0m &&
                value.AvailableAtUtc <= sessionEndUtc);
        using var quoteCursor = quotes.GetEnumerator();
        var hasQuote = quoteCursor.MoveNext();
        var chains = (sourceChains ?? []).Where(value =>
                value.AvailableAtUtc <= sessionEndUtc)
            .OrderBy(value => value.AvailableAtUtc).ToArray();
        var times = bars.Select(value => value.AvailableAtUtc)
            .Concat(observed?.Select(x => x.AvailableAtUtc) ?? [])
            .Concat(recordedEntry is null ? [] : new[] { recordedEntry.FilledAtUtc })
            .Concat(chains.Select(value => value.AvailableAtUtc))
            .Concat(controls.Where(value => value.AvailableAtUtc <= sessionEndUtc).Select(value => value.AvailableAtUtc))
            .Distinct().OrderBy(value => value).ToArray();
        var completedBars = new List<HistoricalReplayBar>();
        var latest = new Dictionary<string, HistoricalReplayQuote>(StringComparer.Ordinal);
        var alternateLatest = new Dictionary<string, HistoricalReplayQuote>(StringComparer.Ordinal);
        var activatedCounterfactualMarkets = new HashSet<string>(StringComparer.Ordinal);
        var closed = new List<HistoricalReplayFill>();
        HistoricalReplayFill[] frameFills = [];
        IReadOnlyList<HistoricalReplayFill> frameClosedPositions = [];
        var pendingEntries = new Dictionary<string, HistoricalReplayCandidate>(
            StringComparer.Ordinal);
        var pendingPartials = new Dictionary<string, HistoricalReplayPartialExit>(
            StringComparer.Ordinal);
        var pendingAddOns = new Dictionary<string, HistoricalReplayAddOn>(
            StringComparer.Ordinal);
        var openPositions = new Dictionary<string, Position>(StringComparer.Ordinal);
        DateTimeOffset? lastEntryAt = null;
        var candidateCount = 0;
        var missingEntry = 0;
        var missingAddOn = 0;
        var unsupportedPartials = new HashSet<string>(StringComparer.Ordinal);
        var missingExit = 0;
        var stale = 0;
        DateTimeOffset? firstUncertainty = null;
        DateTimeOffset? stoppedAt = null;
        void FlagUncertainty(DateTimeOffset at) =>
            firstUncertainty = firstUncertainty is not { } previous || at < previous ? at : previous;
        var barIndex = 0;
        var quoteIndex = 0;
        var eventIndex = 0;
        var chainIndex = 0;
        var controlIndex = 0;
        var observedIndex = 0;
        var observedMarketBars = new Dictionary<string, IReadOnlyList<HistoricalReplayBar>>(StringComparer.Ordinal);
        HistoricalObservedEvaluationContext? observedContext = null;
        var activeControls = HistoricalReplayControlState.Empty;
        void RecordEntry(HistoricalReplayCandidate entry, DateTimeOffset at, string stage, string? reason = null,
            decimal? modeledPrice = null, Position? expiredExit = null) =>
            entryEvidence?.Invoke(new(entry.Symbol, entry.StrategyDecisionAtUtc ?? entry.DecidedAtUtc,
                at, stage, expiredExit?.RemainingQuantity ?? entry.Quantity, reason)
            {
                Strategy = entry.Strategy, LotSize = entry.LotSize, ModeledPrice = modeledPrice,
                ExitTriggerAtUtc = expiredExit is null ? null : expiredExit.ExitTriggeredAtUtc ?? expiredExit.DeadlineUtc,
                ExitDeadlineUtc = expiredExit is null ? null : (expiredExit.ExitTriggeredAtUtc ?? expiredExit.DeadlineUtc) + MaximumQuoteAge,
                ExitReason = expiredExit?.ExitReason
            });
        var chainMarkets = chains.Select(value => value.UnderlyingSymbol).Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        HistoricalReplayBar[] frameBars = [];
        decimal equityPeak = 0m;
        decimal markToMarketDrawdown = 0m;
        decimal peakEntryCapitalExposure = 0m;
        var peakConcurrentPositions = 0;

        HistoricalReplayPortfolioFrame Snapshot(DateTimeOffset atUtc)
        {
            using var measure = timing?.Measure("frame-construction");
            var visibleQuotes = latest.Where(value =>
                    value.Value.IsFreshAsOf(atUtc, MaximumQuoteAge))
                .ToDictionary(value => value.Key, value => value.Value,
                    StringComparer.Ordinal);
            if (frameBars.Length != completedBars.Count) frameBars = completedBars.ToArray();
            var market = new HistoricalReplayFrame(atUtc, frameBars, visibleQuotes) { ObservedEvaluation = observedContext,
                PolicyAtUtc = observedContext?.Clocks.Count == 1 ? observedContext.Clocks[0].PolicyAtUtc : null };
            var (visibleChain, priorChain) = VisibleChains(chains,
                chainIndex, atUtc);
            var latestByUnderlying = new Dictionary<string,
                HistoricalOptionChainFrame>(StringComparer.Ordinal);
            var previousByUnderlying = new Dictionary<string,
                HistoricalOptionChainFrame>(StringComparer.Ordinal);
            foreach (var underlying in chainMarkets)
            {
                var (marketLatest, marketPrevious) = VisibleChains(chains,
                    chainIndex, atUtc, underlying);
                if (marketLatest is not null)
                    latestByUnderlying.Add(underlying, marketLatest);
                if (marketPrevious is not null)
                    previousByUnderlying.Add(underlying, marketPrevious);
            }
            var positionViews = openPositions.Values.OrderBy(value =>
                value.Candidate.Symbol, StringComparer.Ordinal).Select(value =>
                new HistoricalReplayOpenPosition(value.Candidate.Symbol,
                    value.Candidate.Strategy, value.EntryAtUtc,
                    value.EntryPrice, value.LatestPrice,
                    value.RemainingQuantity, value.StopPrice,
                    value.TargetPrice)
                {
                    OriginalQuantity = value.TotalQuantity,
                    InitialStopPrice = value.InitialStopPrice,
                    InitialTargetPrice = value.TargetPrice,
                    UnderlyingDirection = value.Candidate.UnderlyingDirection,
                    SignalRegime = value.Candidate.SignalRegime,
                    DecisionAtUtc = value.Candidate.StrategyDecisionAtUtc ??
                        value.Candidate.DecidedAtUtc,
                    ContractExpiryDate = value.Candidate.ContractExpiryDate,
                    SignalConfidence = value.Candidate.Confidence,
                    LotSize = value.Candidate.LotSize,
                    AddOnQuantity = value.AddOnQuantity,
                    BaseQuantity = value.Candidate.Quantity,
                    HighestObservedPrice = value.HighestObservedPrice,
                    HighestDecisionPrice = value.HighestDecisionPrice
                }).ToArray();
            if (frameFills.Length != closed.Count)
            {
                frameFills = closed.ToArray();
                frameClosedPositions = HistoricalReplayTradeAggregation.CompletedPositions(frameFills);
            }
            return new HistoricalReplayPortfolioFrame(market,
                positionViews.FirstOrDefault(), frameClosedPositions)
            {
                OpenPositions = positionViews,
                Controls = activeControls,
                CompletedFills = frameFills,
                PortfolioOpenPositions = positionViews,
                PortfolioClosedTrades = frameClosedPositions,
                // Legacy single-market views are deliberately absent when
                // multiple underlyings are visible; a composite policy must
                // select its own market-keyed OI frame.
                LatestOptionChain = latestByUnderlying.Count > 1 ? null :
                    latestByUnderlying.Count == 1
                        ? latestByUnderlying.Values.Single() : visibleChain,
                PreviousOptionChain = latestByUnderlying.Count > 1 ? null :
                    latestByUnderlying.Count == 1
                        ? previousByUnderlying.GetValueOrDefault(
                            latestByUnderlying.Keys.Single()) : priorChain,
                LatestOptionChainsByUnderlying = latestByUnderlying,
                PreviousOptionChainsByUnderlying = previousByUnderlying
            };
        }

        T Policy<T>(string operation, Func<HistoricalReplayPortfolioFrame, T> evaluate, HistoricalReplayPortfolioFrame frame)
        {
            using var measure = timing?.Measure(operation);
            return evaluate(frame);
        }

        HistoricalReplayPortfolioFrame ManagementSnapshot(HistoricalReplayPortfolioFrame snapshot)
        {
            if (observedContext is null) return snapshot;
            var positions = snapshot.OpenPositions.Where(x => observedContext.AllowsManagement(PaperMarket(x.Symbol), x.Symbol)).ToArray();
            return snapshot with { OpenPositions = positions, OpenPosition = positions.FirstOrDefault() };
        }

        bool ExtendTarget(HistoricalReplayPortfolioFrame frame, HistoricalReplayOpenPosition position)
        {
            using var measure = timing?.Measure("policy-target");
            return policy.ShouldExtendTarget(frame, position);
        }

        bool ApplyStopUpdates(HistoricalReplayPortfolioFrame snapshot, bool recomputeBeforeQuotes = false)
        {
            var atUtc = snapshot.Market.AvailableAtUtc;
            var stopChanged = false;
            var stopUpdates = Policy("policy-stop", policy.EvaluateStopUpdates, snapshot);
            if (stopUpdates.Select(value => value.Symbol).Distinct(
                    StringComparer.Ordinal).Count() != stopUpdates.Count ||
                stopUpdates.Any(value => value.DecidedAtUtc != atUtc ||
                    value.NewStopPrice <= 0m ||
                    !openPositions.ContainsKey(value.Symbol)))
                throw new InvalidOperationException(
                    "A replay policy emitted an invalid stop update.");
            foreach (var update in stopUpdates)
            {
                var position = openPositions[update.Symbol];
                if (recomputeBeforeQuotes && !update.RecomputedFromInitialRisk) continue;
                if (update.RecomputedFromInitialRisk && (!position.Candidate.RecomputesProtectionFromInitialRisk ||
                        update.NewStopPrice < position.InitialStopPrice))
                    throw new InvalidOperationException("Recomputed protection must preserve the original initial-risk boundary.");
                if (!position.Unpriced &&
                    atUtc - position.LastQuoteAtUtc > MaximumQuoteAge)
                {
                    position.Unpriced = true;
                    stale++;
                    FlagUncertainty(position.EntryAtUtc);
                }
                if (update.NewStopPrice < position.StopPrice && !update.RecomputedFromInitialRisk)
                    throw new InvalidOperationException(
                        "A replay policy cannot loosen a protective stop.");
                if (position.ExitTriggeredAtUtc is not null ||
                    update.NewStopPrice == position.StopPrice ||
                    position.Unpriced) continue;
                position.StopPrice = update.NewStopPrice;
                stopChanged = true;
                if (recomputeBeforeQuotes) continue; // This timestamp's quote tests the recomputed stop below.
                var decisionPrice = position.Candidate.TriggerOnLastPrice &&
                    latest.TryGetValue(update.Symbol, out var decisionQuote)
                    ? decisionQuote.LastPrice : position.LatestPrice;
                if (decisionPrice <= update.NewStopPrice)
                {
                    position.ExitTriggeredAtUtc = atUtc;
                    position.ExitReason = "PolicyStop";
                    pendingAddOns.Remove(update.Symbol);
                }
            }
            return stopChanged;
        }

        void QueuePartialExits(HistoricalReplayPortfolioFrame snapshot,
            IReadOnlySet<string> filledAddOnsThisTime)
        {
            var atUtc = snapshot.Market.AvailableAtUtc;
            var partials = Policy("policy-partial", policy.EvaluatePartialExits, snapshot);
            if (partials.Select(value => value.Symbol).Distinct(
                    StringComparer.Ordinal).Count() != partials.Count)
                throw new InvalidOperationException(
                    "A replay policy requested duplicate partial exits.");
            foreach (var partial in partials)
            {
                // Production processes a qualified winner add-on before its
                // partial-profit branch. The deferred replay order cannot
                // also reduce the position while that buy is pending.
                if (pendingAddOns.ContainsKey(partial.Symbol) ||
                    filledAddOnsThisTime.Contains(partial.Symbol)) continue;
                // A stop/full exit may already have been queued from the earlier
                // as-of snapshot in this timestamp. It supersedes a newly eligible
                // partial; later evidence cannot undo the full-exit decision.
                if (openPositions.TryGetValue(partial.Symbol, out var exiting) &&
                    exiting.ExitTriggeredAtUtc is not null) continue;
                if (partial.NonExecutablePaperQuantity)
                {
                    if (!openPositions.TryGetValue(partial.Symbol, out var unsupportedPosition) ||
                        partial.DecidedAtUtc != atUtc)
                        throw new InvalidOperationException(
                            "A replay policy reported an invalid paper-only partial.");
                    unsupportedPartials.Add(partial.Symbol);
                    FlagUncertainty(unsupportedPosition.EntryAtUtc);
                    continue;
                }
                // A new underlying observation or bar may re-evaluate the same
                // desired partial before the next executable option quote. Keep
                // the original queued order/time; do not submit it twice.
                if (pendingPartials.TryGetValue(partial.Symbol, out var pendingPartial) &&
                    partial.DecidedAtUtc == atUtc && (parameters.RequireDisplayedFillSize ||
                    partial.Quantity == pendingPartial.Quantity && partial.Reason == pendingPartial.Reason)) continue;
                if (partial.DecidedAtUtc != atUtc ||
                    string.IsNullOrWhiteSpace(partial.Reason) ||
                    !openPositions.TryGetValue(partial.Symbol, out var position) ||
                    partial.Quantity <= 0 ||
                    partial.Quantity >= position.RemainingQuantity ||
                    position.Candidate.LotSize is not > 0 ||
                    partial.Quantity % position.Candidate.LotSize.Value != 0 ||
                    position.RemainingQuantity % position.Candidate.LotSize.Value != 0 ||
                    position.Unpriced || position.ExitTriggeredAtUtc is not null ||
                    pendingPartials.ContainsKey(partial.Symbol) ||
                    !snapshot.Market.LatestQuotes.TryGetValue(partial.Symbol,
                        out var quote) || quote.AvailableAtUtc < position.EntryAtUtc)
                    throw new InvalidOperationException(
                        "A replay policy requested an invalid or unprotected partial exit.");
                pendingPartials.Add(partial.Symbol, partial);
            }
        }

        void QueueAddOns(HistoricalReplayPortfolioFrame snapshot)
        {
            var atUtc = snapshot.Market.AvailableAtUtc;
            var addOns = Policy("policy-add-on", policy.EvaluateAddOns, snapshot);
            if (addOns.Select(value => value.Symbol).Distinct(
                    StringComparer.Ordinal).Count() != addOns.Count)
                throw new InvalidOperationException(
                    "A replay policy requested duplicate winner add-ons.");
            foreach (var addOn in addOns)
            {
                // A policy sees filled quantities, not queued reductions. While a
                // partial/terminal sell waits for liquidity, never queue a fresh buy
                // or abort the replay because the filled position is still unchanged.
                if (pendingAddOns.ContainsKey(addOn.Symbol) || pendingPartials.ContainsKey(addOn.Symbol) ||
                    openPositions.TryGetValue(addOn.Symbol, out var reducing) && reducing.ExitTriggeredAtUtc is not null)
                    continue;
                if (addOn.DecidedAtUtc != atUtc ||
                    string.IsNullOrWhiteSpace(addOn.Reason) ||
                    !openPositions.TryGetValue(addOn.Symbol, out var position) ||
                    position.AddOnQuantity > 0 || addOn.Quantity <= 0 ||
                    addOn.MaximumAdditionalRisk < 0m ||
                    position.Candidate.LotSize is not > 0 ||
                    addOn.Quantity % position.Candidate.LotSize.Value != 0 ||
                    position.RemainingQuantity != position.TotalQuantity ||
                    position.Unpriced || position.ExitTriggeredAtUtc is not null ||
                    pendingPartials.ContainsKey(addOn.Symbol) ||
                    !snapshot.Market.LatestQuotes.TryGetValue(addOn.Symbol,
                        out var quote) || quote.AvailableAtUtc < position.EntryAtUtc)
                    throw new InvalidOperationException(
                        "A replay policy requested an invalid or unprotected add-on.");
                pendingAddOns.Add(addOn.Symbol, addOn);
            }
        }

        void QueuePolicyExits(HistoricalReplayPortfolioFrame snapshot)
        {
            var atUtc = snapshot.Market.AvailableAtUtc;
            var exits = Policy("policy-exit", policy.EvaluateExits, snapshot);
            if (exits.Select(value => value.Symbol).Distinct(
                    StringComparer.Ordinal).Count() != exits.Count)
                throw new InvalidOperationException(
                    "A replay policy requested duplicate position exits.");
            foreach (var exit in exits)
            {
                if (exit.DecidedAtUtc != atUtc ||
                    string.IsNullOrWhiteSpace(exit.Reason) ||
                    !openPositions.TryGetValue(exit.Symbol, out var position) ||
                    position.Unpriced ||
                    !snapshot.Market.LatestQuotes.TryGetValue(exit.Symbol,
                        out var quote) || quote.AvailableAtUtc < position.EntryAtUtc)
                    throw new InvalidOperationException(
                        "A replay policy requested an invalid or unpriced position exit.");
                // An observed stop/target has precedence over a policy's
                // simultaneous voluntary-exit request.
                if (position.ExitTriggeredAtUtc is not null)
                {
                    if (position.ExitTriggeredAtUtc == atUtc && exit.Reason == "ManualExit")
                        position.ExitReason = exit.Reason;
                    continue;
                }
                position.ExitTriggeredAtUtc = atUtc;
                position.ExitReason = exit.Reason;
                pendingPartials.Remove(exit.Symbol);
                pendingAddOns.Remove(exit.Symbol);
            }
        }

        void FillEntry(HistoricalReplayCandidate entry, HistoricalReplayQuote quote, DateTimeOffset at)
        {
            if (observedPaperExecution) at = ExecutionAt(entry.Symbol, "Entry", at, quote);
            if (!CanFill(quote, entry.Quantity, buy: true)) return;
            if (entry.SensexResumptionBreak is { } breakout)
            {
                var sampled = observedContext?.Clocks.Where(c => c.Market == "SENSEX")
                    .SelectMany(c => c.ExecutionClocks).LastOrDefault(c =>
                        c.Kind == "Entry" && c.Symbol == entry.Symbol && c.AtUtc == at)?.SensexSpot;
                // Preserve an explicitly absent production observation. For legacy
                // and modeled sessions use only an actual as-of cash-index tick.
                var spot = sampled is not null ? sampled.Quote : latest.GetValueOrDefault("SENSEX");
                if (breakout.Lost(spot, at))
                {
                    pendingEntries.Remove(entry.Symbol);
                    RecordEntry(entry, at, "Entry rejected", "ResumptionBreakLostBeforeEntry");
                    return;
                }
            }
            var price = BuyReferencePrice(quote) * (1m + parameters.EntrySlippagePercent);
            var deadline = entry.PlannedExitAtUtc ?? entry.DecidedAtUtc.AddMinutes(parameters.MaximumHoldMinutes);
            if (entry.PlannedStopPrice is { } stop && (stop <= 0m || stop >= price) ||
                entry.PlannedTargetPrice is { } target && (target <= price || target <= 0m) || deadline <= at)
            {
                pendingEntries.Remove(entry.Symbol);
                missingEntry++;
                RecordEntry(entry, at, "Entry rejected", "The observed fill would invalidate its plan or holding deadline.");
                return;
            }
            openPositions.Add(entry.Symbol, new Position(entry, at, price,
                entry.PlannedStopPrice ?? price * (1m - parameters.StopPercent),
                entry.PlannedTargetPrice ?? price * (1m + parameters.TargetPercent),
                deadline < sessionEndUtc ? deadline : sessionEndUtc,
                SellReferencePrice(quote), ExchangeFor(entry.Symbol),
                quote.OfferPrice is > 0m ? "ObservedOffer" : quote.Source == "GrowwChainReceiptLtp"
                    ? "ObservedChainLtpNonExecutable" : "ModeledLastPrice"));
            Consume(quote, entry.Quantity, buy: true);
            RecordEntry(entry, at, "Entry filled", modeledPrice: price);
            peakEntryCapitalExposure = Math.Max(peakEntryCapitalExposure,
                openPositions.Values.Sum(x => x.EntryPrice * x.RemainingQuantity));
            peakConcurrentPositions = Math.Max(peakConcurrentPositions, openPositions.Count);
            lastEntryAt = at;
            pendingEntries.Remove(entry.Symbol);
        }

        DateTimeOffset ExecutionAt(string symbol, string kind, DateTimeOffset available, HistoricalReplayQuote quote)
        {
            var at = observedContext?.ExecutionAt(PaperMarket(symbol), symbol, kind) ?? available;
            if (at > available || at < quote.AvailableAtUtc)
                throw new InvalidDataException(FormattableString.Invariant(
                    $"Execution clock precedes its observed market input or follows availability: {symbol} {kind}; execution={at:O}, quote={quote.AvailableAtUtc:O}, phase={available:O}."));
            return at;
        }

        var timeIndex = 0;
        while (timeIndex < times.Length || hasQuote || observed is not null && observedIndex < observed.Length)
        {
            var time = timeIndex < times.Length ? times[timeIndex] : DateTimeOffset.MaxValue;
            if (hasQuote && quoteCursor.Current.AvailableAtUtc < time) time = quoteCursor.Current.AvailableAtUtc;
            if (observed is not null && observedIndex < observed.Length && observed[observedIndex].AvailableAtUtc < time)
                time = observed[observedIndex].AvailableAtUtc;
            while (timeIndex < times.Length && times[timeIndex] == time) timeIndex++;
            cancellationToken.ThrowIfCancellationRequested();
            if (recordedEntry is { } recorded && time == recorded.FilledAtUtc)
            {
                var entry = recorded.Candidate;
                openPositions.Add(entry.Symbol, new Position(entry, time, recorded.Price,
                    entry.PlannedStopPrice!.Value, entry.PlannedTargetPrice!.Value,
                    sessionEndUtc, recorded.Price, ExchangeFor(entry.Symbol), "RecordedLedgerEntry"));
                candidateCount++;
                lastEntryAt = time;
                peakEntryCapitalExposure = recorded.Price * entry.Quantity;
                peakConcurrentPositions = 1;
                RecordEntry(entry, time, "Recorded entry", modeledPrice: recorded.Price);
                // Allows stateful exits to capture the underlying observed at entry,
                // before a later underlying quote arrives. No order is filled here.
                ApplyStopUpdates(Snapshot(time));
            }
            if (timing is not null && (++eventIndex & 255) == 0)
                timing.Progress(time, quoteIndex, openPositions.Count);
            if (stopOnExecutionUncertainty)
            {
                // Once the full execution window has passed, a later quote
                // cannot satisfy this exit. Do not run the rest of the session
                // with a ghost position, or assume that it closed.
                foreach (var position in openPositions.Values)
                {
                    var due = position.ExitTriggeredAtUtc ?? position.DeadlineUtc;
                    var reason = time - due > MaximumQuoteAge
                        ? FormattableString.Invariant($"No executable bid for all {position.RemainingQuantity} units within 90 seconds of {position.ExitReason} at {due:O}.")
                        : time - position.LastQuoteAtUtc > MaximumQuoteAge ? "The held contract stopped providing fresh quotes." : null;
                    if (reason is null) continue;
                    FlagUncertainty(position.EntryAtUtc);
                    // A fallback P&L comparison requires the complete entry basis;
                    // don't diagnose a position with an add-on or prior reduction as a simple round trip.
                    var eligible = time - due > MaximumQuoteAge && position.AddOnQuantity == 0 &&
                        position.RemainingQuantity == position.Candidate.Quantity && due + MaximumQuoteAge < sessionEndUtc;
                    RecordEntry(position.Candidate, time, "Exit unsupported", reason, expiredExit: eligible ? position : null);
                }
                if (firstUncertainty is not null) { stoppedAt = time; break; }
            }
            var previousControlIndex = controlIndex;
            while (controlIndex < controls.Length && controls[controlIndex].AvailableAtUtc <= time) controlIndex++;
            if (controlIndex != previousControlIndex)
                activeControls = HistoricalReplayControls.At(controls.AsSpan(0, controlIndex).ToArray(), time);
            var controlState = activeControls;
            if (controlState.BlocksNiftyEntries)
            {
                foreach (var symbol in pendingEntries.Keys.Where(value => value.StartsWith("NIFTY", StringComparison.Ordinal)).ToArray())
                    pendingEntries.Remove(symbol);
                foreach (var symbol in pendingAddOns.Keys.Where(value => value.StartsWith("NIFTY", StringComparison.Ordinal)).ToArray())
                    pendingAddOns.Remove(symbol);
            }
            if (time >= sessionStartUtc && time < sessionEndUtc && controlIndex != previousControlIndex)
                QueuePolicyExits(Snapshot(time));
            var barTargets = new HashSet<string>(StringComparer.Ordinal);
            var quoteTargets = new HashSet<string>(StringComparer.Ordinal);
            var quoteAdmissions = new HashSet<string>(StringComparer.Ordinal);
            var filledAddOnsThisTime = new HashSet<string>(StringComparer.Ordinal);
            while (chainIndex < chains.Length && chains[chainIndex].AvailableAtUtc == time)
                chainIndex++;
            var firstBarIndex = barIndex;
            while (barIndex < bars.Length && bars[barIndex].AvailableAtUtc == time)
            {
                var bar = bars[barIndex++];
                completedBars.Add(bar);
                if (parameters.RequireDisplayedFillSize ||
                    !openPositions.TryGetValue(bar.Symbol, out var open) ||
                    open.Unpriced || open.ExitTriggeredAtUtc is not null ||
                    bar.IntervalSeconds != 60 ||
                    bar.OpenTimeUtc < open.EntryAtUtc ||
                    bar.AvailableAtUtc > open.DeadlineUtc) continue;
                // The minute's high/low ordering is unknowable. If both
                // barriers were touched, trigger the adverse stop first.
                if (bar.Low <= open.StopPrice)
                {
                    open.ExitTriggeredAtUtc = time;
                    open.ExitReason = bar.High >= open.TargetPrice
                        ? "AmbiguousIntrabarStop" : "ObservedBarStop";
                    pendingAddOns.Remove(bar.Symbol);
                }
                else if (bar.High >= open.TargetPrice)
                    barTargets.Add(bar.Symbol);
            }
            var firstObservedIndex = observedIndex;
            var observedClocks = new List<HistoricalObservedEvaluationClock>();
            var marketsThisStep = new HashSet<string>(StringComparer.Ordinal);
            while (observed is not null && observedIndex < observed.Length && observed[observedIndex].AvailableAtUtc == time &&
                marketsThisStep.Add(observed[observedIndex].Market))
            {
                var tick = observed[observedIndex++];
                // Replace this market's visible native versions, including
                // revisions with the same candle key. Never append duplicates.
                if (!observedMarketBars.TryGetValue(tick.Market, out var previousBars) ||
                    !ReferenceEquals(previousBars, tick.CompletedBars) && !previousBars.SequenceEqual(tick.CompletedBars))
                {
                    completedBars.RemoveAll(x => OwnsMarket(tick.Market, x.Symbol));
                    completedBars.AddRange(tick.CompletedBars);
                    observedMarketBars[tick.Market] = tick.CompletedBars;
                    frameBars = [];
                }
                observedClocks.Add(new(tick.Market, tick.Engine, tick.CycleStartedAtUtc, tick.CycleId)
                { EvaluateEntry = tick.EvaluateEntry, ManagedSymbols = tick.ManagedSymbols,
                    PolicyAtUtc = tick.PolicyAtUtc, ExecutionClocks = tick.ExecutionClocks,
                    RequireExecutionClocks = tick.RequireExecutionClocks, EntryQuoteSymbols = tick.EntryQuoteSymbols,
                    ExcludedManagedSymbols = tick.ExcludedManagedSymbols, ExactInputBars = tick.ExactInputBars,
                    BankTrailInputs = tick.BankTrailInputs, ProcessInstanceId = tick.ProcessInstanceId,
                    InvalidationClock = tick.InvalidationClock, ContinuationClock = tick.ContinuationClock,
                    FailedSetupClock = tick.FailedSetupClock,
                    EntryRevalidation = tick.EntryRevalidation });
            }
            if (observed is not null) observedContext = new(observedClocks);
            void RefreshCounterfactualContext()
            {
                if (counterfactualMarket is null) return;
                foreach (var market in new[] { "NIFTY", "SENSEX", "BANKNIFTY" })
                {
                    if (!counterfactualMarket(market) || !activatedCounterfactualMarkets.Add(market)) continue;
                    foreach (var item in alternateLatest.Where(x => OwnsMarket(market, x.Key) && x.Value.IsFreshAsOf(time, MaximumQuoteAge)))
                        latest[item.Key] = item.Value;
                }
                for (var i = firstObservedIndex; i < observedIndex; i++)
                {
                    var tick = observed![i];
                    if (!tick.CompletesAcquisitionCycle || !counterfactualMarket(tick.Market)) continue;
                    var clock = observedClocks[i - firstObservedIndex];
                    observedClocks[i - firstObservedIndex] = clock with
                    { RequireExecutionClocks = false, EntryQuoteSymbols = null, ManagedSymbols = null, ExcludedManagedSymbols = [] };
                }
                observedContext = new(observedClocks);
                // Original acquired inputs keep priority over alternate archive
                // observations at this same phase. No future quote is imported.
                for (var i = firstObservedIndex; i < observedIndex; i++)
                {
                    foreach (var unavailable in observed![i].UnavailableQuoteSymbols) latest.Remove(unavailable);
                    foreach (var quote in observed[i].ObservedQuotes) latest[quote.Symbol] = quote;
                }
            }
            if (observedPaperExecution)
            {
                while (hasQuote && quoteCursor.Current.AvailableAtUtc <= time)
                {
                    var received = quoteCursor.Current;
                    if (received.IsFreshAsOf(time, MaximumQuoteAge))
                    {
                        if (counterfactualMarket is not null) alternateLatest[received.Symbol] = received;
                        if (counterfactualMarket is null || counterfactualMarket(PaperMarket(received.Symbol)))
                            latest[received.Symbol] = received;
                    }
                    quoteIndex++;
                    hasQuote = quoteCursor.MoveNext();
                }
                RefreshCounterfactualContext();
                for (var i = firstObservedIndex; i < observedIndex; i++)
                {
                    foreach (var unavailable in observed![i].UnavailableQuoteSymbols) latest.Remove(unavailable);
                    foreach (var capturedQuote in observed![i].ObservedQuotes)
                    {
                        if (!capturedQuote.IsFreshAsOf(time, MaximumQuoteAge))
                            throw new InvalidDataException("The captured paper input quote is stale or from the future.");
                        latest[capturedQuote.Symbol] = capturedQuote;
                    }
                }
            }
            foreach (var pending in pendingEntries.Values.ToArray())
            {
                if (time - pending.DecidedAtUtc <= MaximumQuoteAge) continue;
                pendingEntries.Remove(pending.Symbol);
                missingEntry++;
                stale++;
                RecordEntry(pending, time, "Entry expired", pending.RequiresDeferredQuoteAdmission || pending.DeferredNiftyAdmission is not null
                    ? "No qualifying quote arrived for admission." : "No eligible fill arrived after admission.");
                FlagUncertainty(pending.StrategyDecisionAtUtc ?? pending.DecidedAtUtc);
            }
            foreach (var pending in pendingAddOns.Values.ToArray())
            {
                if (time - pending.DecidedAtUtc <= MaximumQuoteAge) continue;
                pendingAddOns.Remove(pending.Symbol);
                missingAddOn++;
                stale++;
                FlagUncertainty(openPositions.TryGetValue(pending.Symbol, out var unresolved) ? unresolved.EntryAtUtc : pending.DecidedAtUtc);
            }
            if (parameters.RequireDisplayedFillSize)
            {
                foreach (var pending in pendingPartials.Values.ToArray())
                {
                    if (time - pending.DecidedAtUtc <= MaximumQuoteAge) continue;
                    pendingPartials.Remove(pending.Symbol);
                    unsupportedPartials.Add(pending.Symbol);
                    if (openPositions.TryGetValue(pending.Symbol, out var unresolved))
                        FlagUncertainty(unresolved.EntryAtUtc);
                }
            }
            if (stopOnExecutionUncertainty && firstUncertainty is not null) { stoppedAt = time; break; }
            if ((observed is null ? barIndex != firstBarIndex : observedIndex != firstObservedIndex) && time >= sessionStartUtc &&
                time < sessionEndUtc)
            {
                // A completed bar and quote with the same receipt timestamp
                // have unknown ordering. Evaluate before applying those quotes
                // so neither open-position marks nor closed fills leak forward.
                var snapshot = Snapshot(time);
                foreach (var symbol in barTargets)
                {
                    if (!openPositions.TryGetValue(symbol, out var open) ||
                        open.ExitTriggeredAtUtc is not null) continue;
                    var view = snapshot.OpenPositions.Single(value =>
                        value.Symbol == symbol);
                    if (ExtendTarget(snapshot, view)) continue;
                    open.ExitTriggeredAtUtc = time;
                    open.ExitReason = "ObservedBarTarget";
                    pendingAddOns.Remove(symbol);
                }
                var decisions = (recordedEntry is null ? Policy("policy-entry", policy.Evaluate, snapshot) : []).Where(value =>
                    !controlState.BlocksNiftyEntries || !value.Symbol.StartsWith("NIFTY", StringComparison.Ordinal)).ToArray();
                RefreshCounterfactualContext();
                if (decisions.Any(value => value.DecidedAtUtc != time))
                    throw new InvalidOperationException(
                        "A replay policy emitted an off-frame decision.");
                if (!observedPaperExecution)
                    QueuePolicyExits(ApplyStopUpdates(snapshot) ? Snapshot(time) : snapshot);
                candidateCount += decisions.Length;
                if (entryEvidence is not null)
                    foreach (var decision in decisions) RecordEntry(decision, time, "Candidate");
                if (decisions.Length > 0 && (lastEntryAt is null ||
                    time - lastEntryAt.Value >= TimeSpan.FromMinutes(
                        parameters.MinimumMinutesBetweenEntries)))
                {
                    // Reserve capacity before any later quote arrives. Do not
                    // rank competing proposals with hindsight or stack a symbol.
                    var remaining = parameters.MaximumConcurrentPositions -
                        openPositions.Count - pendingEntries.Count;
                    if (decisions.Length <= remaining && !decisions.Any(value =>
                            value.Quantity <= 0 ||
                            string.IsNullOrWhiteSpace(value.Symbol) ||
                            openPositions.ContainsKey(value.Symbol) ||
                            pendingEntries.ContainsKey(value.Symbol)) &&
                        decisions.Select(value => value.Symbol).Distinct(
                            StringComparer.Ordinal).Count() == decisions.Length)
                        foreach (var decision in decisions.OrderBy(value =>
                            value.Symbol, StringComparer.Ordinal))
                        {
                            pendingEntries.Add(decision.Symbol, decision);
                            RecordEntry(decision, time, "Queued");
                        }
                }
            }
            var firstQuoteIndex = quoteIndex;
            var quoteBatch = new List<HistoricalReplayQuote>();
            using (timing?.Measure("quote-batch-read"))
            while (hasQuote && quoteCursor.Current.AvailableAtUtc == time)
            {
                var quote = quoteCursor.Current;
                hasQuote = quoteCursor.MoveNext();
                quoteIndex++;
                // Require an as-of receipt and reject future source timestamps;
                // last-trade age is not itself the age of a current order book.
                if (!quote.IsFreshAsOf(time, MaximumQuoteAge)) continue;
                if (parameters.AllowObservedBackupBooks && quote.Source == Broker.HistoricalQuoteObservation.UpstoxSnapshot)
                {
                    // A recorder restart must not replenish identical displayed
                    // liquidity merely by assigning a new observation clock.
                    var liquidityAt = quote.BackupLiquidityAtUtc ?? quote.AvailableAtUtc;
                    if (backupBooks.TryGetValue(quote.Symbol, out var priorBook) &&
                        quote.BidPrice == priorBook.BidPrice && quote.OfferPrice == priorBook.OfferPrice &&
                        quote.BidQuantity == priorBook.BidQuantity && quote.OfferQuantity == priorBook.OfferQuantity)
                        liquidityAt = priorBook.BackupLiquidityAtUtc!.Value;
                    quote = quote with { BackupLiquidityAtUtc = liquidityAt };
                    backupBooks[quote.Symbol] = quote;
                }
                latest[quote.Symbol] = quote;
                quoteBatch.Add(quote);
            }
            if (quoteBatch.Count > 0 && openPositions.Values.Any(value => value.Candidate.RecomputesProtectionFromInitialRisk))
                ApplyStopUpdates(Snapshot(time), recomputeBeforeQuotes: true);
            using (timing?.Measure("quote-execution"))
            foreach (var quote in quoteBatch)
            {
                // Paper engines act on their polling clock, not every broker
                // tick. Keep ticks visible without adding position evaluations.
                if (observedPaperExecution) continue;
                // A recorded withdrawn/one-sided book must invalidate the latest
                // liquidity, not silently fill at LTP. Keep it in the as-of frame.
                if (quote.Source == "GrowwFeedSample" && !quote.HasExecutableBook() &&
                    !parameters.RequireDisplayedFillSize)
                {
                    if (openPositions.TryGetValue(quote.Symbol, out var illiquid)) illiquid.Unpriced = true;
                    continue;
                }
                if (openPositions.TryGetValue(quote.Symbol, out var open))
                {
                    if (quote.AvailableAtUtc - open.LastQuoteAtUtc > MaximumQuoteAge)
                    {
                        open.Unpriced = true;
                        stale++;
                        FlagUncertainty(open.EntryAtUtc);
                    }
                    else if (!open.Unpriced)
                    {
                        var liquidationMark = SellReferencePrice(quote);
                        var canMark = !parameters.RequireDisplayedFillSize || quote.HasExecutableBook();
                        var decisionMark = open.Candidate.TriggerOnLastPrice
                            ? quote.LastPrice : liquidationMark;
                        if (canMark)
                        {
                            open.HighestObservedPrice = Math.Max(open.HighestObservedPrice, liquidationMark);
                            open.LowestObservedPrice = Math.Min(open.LowestObservedPrice, liquidationMark);
                        }
                        if (canMark || open.Candidate.TriggerOnLastPrice)
                            open.HighestDecisionPrice = Math.Max(open.HighestDecisionPrice, decisionMark);
                        // A queued reduction cannot fill through a protective
                        // stop touched by this same quote. Its internal order
                        // relative to that stop is unknown, so take the
                        // adverse event first and await a later exit quote.
                        if (open.ExitTriggeredAtUtc is null &&
                            quote.AvailableAtUtc > open.EntryAtUtc &&
                            quote.AvailableAtUtc <= open.DeadlineUtc &&
                            (canMark || open.Candidate.TriggerOnLastPrice) && decisionMark <= open.StopPrice)
                        {
                            open.ExitTriggeredAtUtc = quote.AvailableAtUtc;
                            open.ExitReason = "ObservedStop";
                            pendingPartials.Remove(quote.Symbol);
                            pendingAddOns.Remove(quote.Symbol);
                        }
                        if (pendingAddOns.TryGetValue(quote.Symbol,
                                out var addOn) &&
                            quote.AvailableAtUtc > addOn.DecidedAtUtc &&
                            CanFill(quote, addOn.Quantity, buy: true))
                        {
                            pendingAddOns.Remove(quote.Symbol);
                            var addOnPrice = BuyReferencePrice(quote) *
                                (1m + parameters.EntrySlippagePercent);
                            if (open.ExitTriggeredAtUtc is null &&
                                quote.AvailableAtUtc <= open.DeadlineUtc &&
                                quote.AvailableAtUtc - addOn.DecidedAtUtc <=
                                MaximumQuoteAge &&
                                addOnPrice > open.StopPrice &&
                                (addOnPrice - open.StopPrice) * addOn.Quantity <=
                                addOn.MaximumAdditionalRisk)
                            {
                                open.AddOnQuantity = addOn.Quantity;
                                open.AddOnPrice = addOnPrice;
                                open.AddOnAt = quote.AvailableAtUtc;
                                open.RemainingQuantity += addOn.Quantity;
                                Consume(quote, addOn.Quantity, buy: true);
                                filledAddOnsThisTime.Add(quote.Symbol);
                                peakEntryCapitalExposure = Math.Max(
                                    peakEntryCapitalExposure,
                                    openPositions.Values.Sum(value =>
                                        value.EntryPrice * value.RemainingQuantity));
                            }
                            else if (open.ExitTriggeredAtUtc is null)
                            {
                                missingAddOn++;
                                FlagUncertainty(open.EntryAtUtc);
                            }
                        }
                        if (pendingPartials.TryGetValue(quote.Symbol,
                                out var partial) &&
                            quote.AvailableAtUtc > partial.DecidedAtUtc &&
                            CanFill(quote, partial.Quantity, buy: false))
                        {
                            pendingPartials.Remove(quote.Symbol);
                            if (open.ExitTriggeredAtUtc is null &&
                                quote.AvailableAtUtc <= open.DeadlineUtc &&
                                quote.AvailableAtUtc - partial.DecidedAtUtc <=
                                MaximumQuoteAge)
                            {
                                closed.Add(Close(open, quote, parameters,
                                    partial.Quantity, partial.Reason));
                                Consume(quote, partial.Quantity, buy: false);
                                open.RemainingQuantity -= partial.Quantity;
                            }
                            else if (open.ExitTriggeredAtUtc is null &&
                                     quote.AvailableAtUtc <= open.DeadlineUtc)
                            {
                                open.Unpriced = true;
                                stale++;
                                FlagUncertainty(open.EntryAtUtc);
                            }
                        }
                        if (!open.Unpriced && open.ExitTriggeredAtUtc is not null)
                        {
                            if (quote.AvailableAtUtc > open.ExitTriggeredAtUtc.Value &&
                                quote.AvailableAtUtc - open.ExitTriggeredAtUtc.Value <= MaximumQuoteAge &&
                                CanFill(quote, open.RemainingQuantity, buy: false))
                            {
                                closed.Add(Close(open, quote, parameters,
                                    open.RemainingQuantity, open.ExitReason));
                                Consume(quote, open.RemainingQuantity, buy: false);
                                openPositions.Remove(quote.Symbol);
                                pendingAddOns.Remove(quote.Symbol);
                            }
                        }
                        else if (!open.Unpriced &&
                                 quote.AvailableAtUtc > open.EntryAtUtc)
                        {
                            if (quote.AvailableAtUtc > open.DeadlineUtc)
                            {
                                // The time exit was triggered at its deadline, not by
                                // the later quote used to model the fill.
                                if (quote.AvailableAtUtc - open.DeadlineUtc <= MaximumQuoteAge &&
                                    CanFill(quote, open.RemainingQuantity, buy: false))
                                {
                                    open.ExitReason = "TimeExit";
                                    closed.Add(Close(open, quote, parameters,
                                        open.RemainingQuantity,
                                        open.ExitReason));
                                    Consume(quote, open.RemainingQuantity, buy: false);
                                    openPositions.Remove(quote.Symbol);
                                    pendingAddOns.Remove(quote.Symbol);
                                }
                                else if (quote.AvailableAtUtc - open.DeadlineUtc > MaximumQuoteAge)
                                    open.Unpriced = true;
                            }
                            else if ((canMark || open.Candidate.TriggerOnLastPrice) && decisionMark <= open.StopPrice)
                            {
                                open.ExitTriggeredAtUtc = quote.AvailableAtUtc;
                                open.ExitReason = "ObservedStop";
                            }
                            else if ((canMark || open.Candidate.TriggerOnLastPrice) && decisionMark >= open.TargetPrice)
                                quoteTargets.Add(quote.Symbol);
                        }
                    }
                    if (openPositions.ContainsKey(quote.Symbol))
                    {
                        if (!parameters.RequireDisplayedFillSize || quote.HasExecutableBook())
                            open.LatestPrice = SellReferencePrice(quote);
                        open.LastQuoteAtUtc = quote.AvailableAtUtc;
                    }
                }
                if (pendingEntries.TryGetValue(quote.Symbol, out var pendingEntry) &&
                    !openPositions.ContainsKey(quote.Symbol) &&
                    quote.AvailableAtUtc > pendingEntry.DecidedAtUtc &&
                    quote.AvailableAtUtc - pendingEntry.DecidedAtUtc <= MaximumQuoteAge)
                {
                    if (pendingEntry.DeferredNiftyAdmission is not null ||
                        pendingEntry.RequiresDeferredQuoteAdmission)
                    {
                        if (parameters.RequireDisplayedFillSize && !CanFill(quote, 1, buy: true))
                            continue;
                        quoteAdmissions.Add(quote.Symbol);
                        continue;
                    }
                    FillEntry(pendingEntry, quote, time);
                }
            }
            if (stopOnExecutionUncertainty && firstUncertainty is not null) { stoppedAt = time; break; }
            if (quoteAdmissions.Count > 0)
            {
                var snapshot = Snapshot(time);
                foreach (var symbol in quoteAdmissions)
                {
                    var pending = pendingEntries[symbol];
                    if (pending.MaximumAdmissionQuoteDelaySeconds is { } maximumDelay &&
                        (time - pending.DecidedAtUtc > TimeSpan.FromSeconds(maximumDelay) ||
                        latest[symbol].BidPrice is not > 0m || latest[symbol].OfferPrice is not > 0m))
                    {
                        pendingEntries.Remove(symbol);
                        missingEntry++;
                        stale++;
                        RecordEntry(pending, time, "Admission expired", "The admission quote missed the strategy's freshness or bid/ask requirement.");
                        FlagUncertainty(pending.StrategyDecisionAtUtc ?? pending.DecidedAtUtc);
                        continue;
                    }
                    HistoricalReplayCandidate? admitted;
                    using (timing?.Measure("policy-admission"))
                        admitted = policy.AssessDeferredEntry(snapshot, pending, latest[symbol]);
                    pendingEntries.Remove(symbol);
                    if (admitted is null)
                    {
                        RecordEntry(pending, time, "Admission rejected", "The archived policy declined the observed quote.");
                        continue;
                    }
                    if (admitted.Symbol != symbol ||
                        admitted.DecidedAtUtc != time ||
                        admitted.DeferredNiftyAdmission is not null ||
                        admitted.RequiresDeferredQuoteAdmission ||
                        admitted.Quantity <= 0 ||
                        admitted.PlannedStopPrice is not > 0m ||
                        admitted.PlannedTargetPrice is not > 0m)
                        throw new InvalidOperationException(
                            "Deferred quote admission emitted an invalid entry plan.");
                    pendingEntries.Add(symbol, admitted);
                    RecordEntry(admitted, time, "Admitted");
                }
            }
            if (stopOnExecutionUncertainty && firstUncertainty is not null) { stoppedAt = time; break; }
            // A protective policy may react to a newly observed option quote
            // without waiting for another completed index bar. The quote is
            // visible only after its entire timestamp batch is processed; a
            // resulting stop can fill no earlier than a subsequent quote.
            if (!observedPaperExecution && quoteIndex != firstQuoteIndex && openPositions.Count > 0 &&
                time >= sessionStartUtc && time < sessionEndUtc)
            {
                var snapshot = Snapshot(time);
                if (ApplyStopUpdates(snapshot)) snapshot = Snapshot(time);
                foreach (var symbol in quoteTargets)
                {
                    if (!openPositions.TryGetValue(symbol, out var open) ||
                        open.ExitTriggeredAtUtc is not null) continue;
                    var view = snapshot.OpenPositions.Single(value =>
                        value.Symbol == symbol);
                    if (ExtendTarget(snapshot, view)) continue;
                    open.ExitTriggeredAtUtc = time;
                    open.ExitReason = "ObservedTarget";
                    pendingAddOns.Remove(symbol);
                }
                QueuePolicyExits(snapshot);
                QueueAddOns(snapshot);
                QueuePartialExits(snapshot, filledAddOnsThisTime);
            }
            if (observedPaperExecution && observedContext is { Clocks.Count: > 0 })
            {
                // Independent policy decisions, never recorded accepted trades.
                foreach (var open in openPositions.Values)
                {
                    var market = PaperMarket(open.Candidate.Symbol);
                    if (!observedContext.AllowsManagement(market, open.Candidate.Symbol) ||
                        !latest.TryGetValue(open.Candidate.Symbol, out var quote) ||
                        !quote.IsFreshAsOf(time, MaximumQuoteAge)) continue;
                    var price = market == "NIFTY" ? SellReferencePrice(quote) : quote.LastPrice;
                    open.LatestPrice = price; open.LastQuoteAtUtc = time;
                    open.HighestObservedPrice = Math.Max(open.HighestObservedPrice, price);
                    open.LowestObservedPrice = Math.Min(open.LowestObservedPrice, price);
                    open.HighestDecisionPrice = Math.Max(open.HighestDecisionPrice, price);
                }
                ApplyStopUpdates(ManagementSnapshot(Snapshot(time)), recomputeBeforeQuotes: true);
                foreach (var open in openPositions.Values)
                {
                    if (!observedContext.AllowsManagement(PaperMarket(open.Candidate.Symbol), open.Candidate.Symbol) || open.LastQuoteAtUtc != time) continue;
                    if (open.ExitTriggeredAtUtc is null && open.LatestPrice <= open.StopPrice)
                    { open.ExitTriggeredAtUtc = time; open.ExitReason = "ObservedStop"; }
                    if (open.ExitTriggeredAtUtc is null && time >= open.DeadlineUtc)
                    { open.ExitTriggeredAtUtc = time; open.ExitReason = "TimeExit"; }
                    if (open.ExitTriggeredAtUtc is null && open.LatestPrice >= open.TargetPrice &&
                        !ExtendTarget(Snapshot(time), Snapshot(time).OpenPositions.Single(x => x.Symbol == open.Candidate.Symbol)))
                    { open.ExitTriggeredAtUtc = time; open.ExitReason = "ObservedTarget"; }
                }
                var paperSnapshot = ManagementSnapshot(Snapshot(time));
                if (ApplyStopUpdates(paperSnapshot)) paperSnapshot = ManagementSnapshot(Snapshot(time));
                QueuePolicyExits(paperSnapshot);
                QueueAddOns(paperSnapshot);
                QueuePartialExits(paperSnapshot, filledAddOnsThisTime);
                foreach (var open in openPositions.Values.ToArray())
                {
                    var symbol = open.Candidate.Symbol;
                    var market = PaperMarket(symbol);
                    var kind = open.ExitTriggeredAtUtc is not null ? "Exit" : pendingAddOns.ContainsKey(symbol) ? "AddOn" : "Partial";
                    if ((!observedContext.AllowsManagement(market, symbol) && observedContext.ExecutionAt(market, symbol, kind) is null) ||
                        !observedContext.CanExecute(market, symbol, kind) || !latest.TryGetValue(symbol, out var quote) ||
                        !quote.IsFreshAsOf(time, MaximumQuoteAge)) continue;
                    var receipt = quote with { AvailableAtUtc = ExecutionAt(symbol, kind, time, quote) };
                    if (open.ExitTriggeredAtUtc is not null)
                    {
                        if (open.ExitTriggeredAtUtc > receipt.AvailableAtUtc)
                            open.ExitTriggeredAtUtc = observedContext.PolicyAt(market) ?? receipt.AvailableAtUtc;
                        closed.Add(Close(open, receipt, parameters, open.RemainingQuantity, open.ExitReason, paperExecution: true));
                        openPositions.Remove(symbol); pendingPartials.Remove(symbol); pendingAddOns.Remove(symbol);
                        continue;
                    }
                    if (pendingAddOns.Remove(symbol, out var addOn))
                    {
                        var price = BuyReferencePrice(quote);
                        if (price > open.StopPrice && (price - open.StopPrice) * addOn.Quantity <= addOn.MaximumAdditionalRisk)
                        {
                            open.AddOnQuantity = addOn.Quantity; open.AddOnPrice = price; open.AddOnAt = receipt.AvailableAtUtc;
                            open.RemainingQuantity += addOn.Quantity;
                            peakEntryCapitalExposure = Math.Max(peakEntryCapitalExposure,
                                openPositions.Values.Sum(x => x.EntryPrice * x.RemainingQuantity));
                        }
                        else { missingAddOn++; FlagUncertainty(open.EntryAtUtc); }
                    }
                    if (pendingPartials.Remove(symbol, out var partial))
                    {
                        closed.Add(Close(open, receipt, parameters, partial.Quantity, partial.Reason, paperExecution: true));
                        open.RemainingQuantity -= partial.Quantity;
                    }
                }
                foreach (var pending in pendingEntries.Values.ToArray())
                {
                    var market = PaperMarket(pending.Symbol);
                    if (!observedContext.AllowsEntry(market) || !observedContext.AllowsEntryQuote(market, pending.Symbol) ||
                        !observedContext.CanExecute(market, pending.Symbol, "Entry") || !latest.TryGetValue(pending.Symbol, out var quote) ||
                        !quote.IsFreshAsOf(time, MaximumQuoteAge)) continue;
                    var admitted = pending;
                    if (pending.DeferredNiftyAdmission is not null || pending.RequiresDeferredQuoteAdmission)
                    {
                        // Source freshness and original final-entry revalidation
                        // remain enforced by the shared policy. Admission is a
                        // new decision when the requested quote returns, not a
                        // five-second expiry on earlier signal computation.
                        var admissionAttempt = pending with { DecidedAtUtc = time,
                            StrategyDecisionAtUtc = pending.StrategyDecisionAtUtc ?? pending.DecidedAtUtc };
                        admitted = policy.AssessDeferredEntry(Snapshot(time), admissionAttempt, quote with
                        { AvailableAtUtc = time, SourceReceivedAtUtc = quote.SourceReceivedAtUtc ?? quote.AvailableAtUtc });
                        pendingEntries.Remove(pending.Symbol);
                        if (admitted is null) { RecordEntry(pending, time, "Admission rejected"); continue; }
                        if (admitted.Symbol != pending.Symbol || admitted.Quantity <= 0 || admitted.DecidedAtUtc != time ||
                            admitted.DeferredNiftyAdmission is not null || admitted.RequiresDeferredQuoteAdmission)
                            throw new InvalidOperationException("Observed paper admission emitted an invalid entry plan.");
                        RecordEntry(admitted, time, "Admitted");
                    }
                    FillEntry(admitted, quote, time);
                }
                foreach (var tick in observed!.Skip(firstObservedIndex).Take(observedIndex - firstObservedIndex)
                             .Where(x => (x.Phase == "CycleCompleted" || x.CompletesAcquisitionCycle) && x.Engine == "regular"))
                {
                    // Paper entry attempts do not remain queued across engine
                    // cycles. No usable quote in a completed synchronous attempt
                    // means no entry, not a stale order shadowing the next setup.
                    foreach (var pending in pendingEntries.Values.Where(x => PaperMarket(x.Symbol) == tick.Market).ToArray())
                    {
                        pendingEntries.Remove(pending.Symbol);
                        RecordEntry(pending, time, "Attempt completed without admission quote");
                    }
                }
            }
            // Same-timestamp leg quotes have unknown internal ordering. Mark
            // the combined portfolio once after the entire timestamp batch;
            // otherwise an invented intermediate leg order distorts drawdown.
            var markedEquity = closed.Sum(value => value.NetPnl);
            foreach (var position in openPositions.Values)
            {
                if (position.Unpriced || time - position.LastQuoteAtUtc >
                    MaximumQuoteAge) continue;
                var liquidation = Math.Max(0.01m, position.LatestPrice *
                    (1m - parameters.ExitSlippagePercent));
                var estimatedCosts = EstimatedCosts(position, liquidation,
                    position.RemainingQuantity, position.ExchangeCode);
                markedEquity += (liquidation - position.EntryPrice) *
                    position.RemainingQuantity - estimatedCosts;
            }
            if (openPositions.Values.All(position => !position.Unpriced &&
                time - position.LastQuoteAtUtc <= MaximumQuoteAge &&
                latest.TryGetValue(position.Candidate.Symbol, out var mark) &&
                CanFill(mark, position.RemainingQuantity, buy: false)))
            {
                equityPeak = Math.Max(equityPeak, markedEquity);
                markToMarketDrawdown = Math.Max(markToMarketDrawdown,
                    equityPeak - markedEquity);
            }
            if (stopOnExecutionUncertainty && firstUncertainty is not null) { stoppedAt = time; break; }
        }
        missingEntry += pendingEntries.Count;
        missingAddOn += pendingAddOns.Count;
        missingExit += openPositions.Count;
        if (entryEvidence is not null && stoppedAt is null)
        {
            foreach (var entry in pendingEntries.Values)
                RecordEntry(entry, sessionEndUtc, "Entry unresolved", "The window ended before the entry could fill.");
            foreach (var open in openPositions.Values)
                RecordEntry(open.Candidate, sessionEndUtc, "Exit unresolved", "The window ended without a supported exit.");
        }
        foreach (var position in openPositions.Values) FlagUncertainty(position.EntryAtUtc);
        foreach (var entry in pendingEntries.Values) FlagUncertainty(entry.StrategyDecisionAtUtc ?? entry.DecidedAtUtc);
        foreach (var addOn in pendingAddOns.Values) FlagUncertainty(addOn.DecidedAtUtc);
        var equity = closed.Sum(value => value.NetPnl);
        return new(closed, candidateCount, missingEntry, missingExit, stale,
            equity, markToMarketDrawdown,
            (observedPaperExecution ?
            "Observed-clock PAPER semantics: independent policy decisions use captured input versions; offer entries and same-observation paper exits, not live liquidity guarantees. " :
            "Portfolio-aware completed-bar replay. Entry and stop/target exit fills require " +
            "a later fresh option quote; time exits use the first fresh post-deadline quote. " +
            (parameters.RequireDisplayedFillSize
                ? "Fills wait for fresh recorded top-of-book size; drawdown uses only size-supported liquidation marks. "
                : "Maximum drawdown includes sampled open-position liquidation marks. Observed offer/bid are used when present; otherwise option LTP is a non-executable proxy. ") +
            "Configured slippage and charges are modeled. Concurrent " +
            "positions require explicit research capacity. Partial reductions " +
            "fill only on later fresh quotes; entry costs are allocated once " +
            "across exit tranches. Same-contract winner add-ons use a later " +
            "fresh buy quote and separately charged entry; their pre-add-on " +
            "marks cannot establish a whole-size profit peak. Production portfolio " +
            "risk and specialty-strategy decisions are not reproduced."))
        {
            PeakEntryCapitalExposure = peakEntryCapitalExposure,
            PeakConcurrentPositions = peakConcurrentPositions,
            MissingAddOnQuoteCount = missingAddOn,
            UnsupportedPartialCount = unsupportedPartials.Count,
            FirstExecutionUncertaintyAtUtc = firstUncertainty,
            StoppedOnUncertaintyAtUtc = stoppedAt
        };
    }

    private static HistoricalReplayFill Close(Position open, HistoricalReplayQuote exit,
        HistoricalReplayParameters parameters,
        int quantity, string reason, bool paperExecution = false)
    {
        var paperLtp = paperExecution && PaperMarket(open.Candidate.Symbol) != "NIFTY" &&
            reason != BankNiftyConfirmedTrail.ExitReason;
        var exitPrice = Math.Max(0.01m, (paperLtp ? exit.LastPrice : SellReferencePrice(exit)) *
            (1m - parameters.ExitSlippagePercent));
        var gross = (exitPrice - open.EntryPrice) * quantity;
        decimal CostsAt(decimal price) => paperExecution && PaperMarket(open.Candidate.Symbol) != "NIFTY"
            ? PaperTradingCostModel.CalculateOptionCharges([
                new(PaperOptionTransactionSide.Buy, open.EntryPrice, quantity),
                new(PaperOptionTransactionSide.Sell, price, quantity)], open.ExchangeCode).Total
            : EstimatedCosts(open, price, quantity, open.ExchangeCode);
        var costs = CostsAt(exitPrice);
        decimal ModeledNetAt(decimal observedPrice)
        {
            var modeledExit = Math.Max(0.01m, observedPrice *
                (1m - parameters.ExitSlippagePercent));
            var modeledCosts = CostsAt(modeledExit);
            return (modeledExit - open.EntryPrice) * quantity -
                modeledCosts;
        }
        // Earlier premium marks carried a smaller quantity before an add-on;
        // multiplying them by the final size would invent a basket peak.
        decimal? sampledPeak = open.AddOnQuantity > 0 ? null :
            Math.Max(0m, ModeledNetAt(open.HighestObservedPrice));
        decimal? sampledAdverse = open.AddOnQuantity > 0 ? null :
            Math.Min(0m, ModeledNetAt(open.LowestObservedPrice));
        var net = gross - costs;
        var partial = quantity < open.RemainingQuantity;
        open.EntryCostAllocated += EntryCostShare(open, quantity,
            open.ExchangeCode);
        return new(open.Candidate.Symbol, open.Candidate.Strategy,
            open.Candidate.StrategyDecisionAtUtc ?? open.Candidate.DecidedAtUtc,
            open.EntryAtUtc, exit.AvailableAtUtc,
            open.EntryPrice, exitPrice, quantity, gross,
            costs, net, reason)
        {
            IsPartialExit = partial,
            ExchangeCode = open.ExchangeCode,
            OriginalQuantity = open.TotalQuantity,
            EntryUnits = open.Candidate.Quantity, OriginalEntryPremium = open.BaseEntryPrice,
            AddOnAt = open.AddOnAt, AddOnUnits = open.AddOnQuantity, AddOnPremium = open.AddOnPrice,
            EntryPriceSource = open.EntryPriceSource,
            ExitPriceSource = paperLtp ? "ObservedPaperLtp" : exit.BidPrice is > 0m
                ? "ObservedBid" : exit.Source == "GrowwChainReceiptLtp"
                    ? "ObservedChainLtpNonExecutable" : "ModeledLastPrice",
            InitialStopPrice = open.InitialStopPrice,
            FinalStopPrice = open.StopPrice,
            InitialTargetPrice = open.TargetPrice,
            FinalTargetPrice = open.TargetPrice,
            ObservedPeakNetPnl = sampledPeak,
            ObservedAdverseNetPnl = sampledAdverse,
            SampledProfitGiveback = sampledPeak is { } peak
                ? Math.Max(0m, peak - net) : null
        };
    }

    private static decimal EstimatedCosts(Position open, decimal exitPrice,
        int quantity, string exchangeCode)
    {
        if (open.EntryCostAllocated == 0m &&
            quantity == open.TotalQuantity)
            return PaperTradingCostModel.CalculateOptionCharges([
                .. EntryTransactions(open),
                new(PaperOptionTransactionSide.Sell, exitPrice, quantity)
            ], exchangeCode).Total;
        return EntryCostShare(open, quantity, exchangeCode) +
            PaperTradingCostModel.CalculateOptionCharges([
                new(PaperOptionTransactionSide.Sell, exitPrice, quantity)
            ], exchangeCode).Total;
    }

    private static decimal EntryCostShare(Position open, int quantity,
        string exchangeCode)
    {
        var total = PaperTradingCostModel.CalculateOptionCharges(
            EntryTransactions(open), exchangeCode).Total;
        var unallocated = Math.Max(0m, total - open.EntryCostAllocated);
        return quantity == open.RemainingQuantity
            ? unallocated
            : Math.Min(unallocated,
                decimal.Round(total * quantity / open.TotalQuantity,
                    2, MidpointRounding.AwayFromZero));
    }

    private static PaperOptionTransaction[] EntryTransactions(Position open) =>
        open.AddOnPrice is { } addOnPrice
            ? [new(PaperOptionTransactionSide.Buy, open.BaseEntryPrice,
                   open.Candidate.Quantity),
               new(PaperOptionTransactionSide.Buy, addOnPrice,
                   open.AddOnQuantity)]
            : [new(PaperOptionTransactionSide.Buy, open.BaseEntryPrice,
                open.Candidate.Quantity)];

    private static decimal BuyReferencePrice(HistoricalReplayQuote quote) =>
        quote.OfferPrice is > 0m ? quote.OfferPrice.Value : quote.LastPrice;

    private static decimal SellReferencePrice(HistoricalReplayQuote quote) =>
        quote.BidPrice is > 0m ? quote.BidPrice.Value : quote.LastPrice;

    private static string PaperMarket(string symbol)
    {
        if (symbol.StartsWith("BANKNIFTY", StringComparison.Ordinal) || symbol.StartsWith("NSE-BANKNIFTY-", StringComparison.Ordinal)) return "BANKNIFTY";
        if (symbol.StartsWith("NIFTY", StringComparison.Ordinal) || symbol.StartsWith("NSE-NIFTY-", StringComparison.Ordinal)) return "NIFTY";
        if (symbol.StartsWith("SENSEX", StringComparison.Ordinal) || symbol.StartsWith("BSE-SENSEX-", StringComparison.Ordinal)) return "SENSEX";
        throw new InvalidOperationException("Observed paper execution requires an identified index contract.");
    }

    private static bool OwnsMarket(string market, string symbol) => symbol.StartsWith(market, StringComparison.Ordinal) ||
        symbol.StartsWith("NSE-" + market + "-", StringComparison.Ordinal) || symbol.StartsWith("BSE-" + market + "-", StringComparison.Ordinal);

    private static (HistoricalOptionChainFrame? Latest,
        HistoricalOptionChainFrame? Previous) VisibleChains(
        HistoricalOptionChainFrame[] chains, int observedCount,
        DateTimeOffset decisionAtUtc, string? underlying = null)
    {
        // Production selects the two newest *source* timestamps, not the
        // latest receipt. Receipt time still gates as-of visibility so a
        // delayed or out-of-order arrival cannot leak into an earlier frame.
        var cutoff = decisionAtUtc.AddMinutes(-3);
        HistoricalOptionChainFrame? first = null, second = null;
        // Source time cannot exceed receipt time. Older receipts cannot qualify.
        for (var i = observedCount - 1; i >= 0 && chains[i].AvailableAtUtc >= cutoff; i--)
        {
            var candidate = chains[i];
            if (candidate.AvailableAtUtc >= decisionAtUtc || candidate.SourceTimestampUtc < cutoff ||
                underlying is not null && candidate.UnderlyingSymbol != underlying) continue;
            // Iterate backward; for exact ties the earlier original row wins,
            // matching the previous stable descending ordering.
            if (first is null || Ahead(candidate, first)) { second = first; first = candidate; }
            else if (second is null || Ahead(candidate, second)) second = candidate;
        }
        return (first, first is not null && second?.ExpiryDate == first.ExpiryDate ? second : null);

        static bool Ahead(HistoricalOptionChainFrame x, HistoricalOptionChainFrame y) =>
            x.SourceTimestampUtc > y.SourceTimestampUtc || x.SourceTimestampUtc == y.SourceTimestampUtc && x.AvailableAtUtc >= y.AvailableAtUtc;
    }

    private static void ValidateInputs(IReadOnlyList<HistoricalReplayBar> bars,
        IReadOnlyList<HistoricalReplayQuote> quotes,
        IReadOnlyList<HistoricalOptionChainFrame> chains, CancellationToken cancellationToken)
    {
        if (bars.Any(value => string.IsNullOrWhiteSpace(value.Symbol) ||
                value.IntervalSeconds <= 0 || value.Open <= 0m || value.Close <= 0m ||
                value.Low <= 0m || value.High < Math.Max(value.Open, value.Close) ||
                value.Low > Math.Min(value.Open, value.Close) || value.Volume < 0 ||
                value.OpenInterest is < 0m) ||
            bars.GroupBy(value => (value.Symbol, value.OpenTimeUtc,
                    value.IntervalSeconds)).Any(group => group.Count() > 1))
            throw new ArgumentException("Replay bars contain invalid or duplicate observations.");
        HistoricalReplayQuote? previous = null;
        foreach (var value in HistoricalQuotePaths.Ordered(quotes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(value.Symbol) ||
                value.LastPrice <= 0m || value.Volume is < 0 ||
                value.OpenInterest is < 0m || value.BidPrice is <= 0m ||
                value.SourceAtUtc > value.AvailableAtUtc || value.DepthSourceAtUtc > value.AvailableAtUtc ||
                value.SourceReceivedAtUtc > value.AvailableAtUtc ||
                value.FreshnessCheckedAtUtc > value.FreshnessScopeAtUtc || value.FreshnessScopeAtUtc < value.AvailableAtUtc ||
                value.FreshnessCheckedAtUtc is not null && value.FreshnessScopeAtUtc is null ||
                value.OfferPrice is <= 0m ||
                value.BidPrice is not null && value.OfferPrice is not null &&
                value.BidPrice > value.OfferPrice ||
                previous is not null && HistoricalQuoteOrderComparer.Instance.Compare(previous, value) >= 0)
                throw new ArgumentException("Replay quotes contain invalid or duplicate observations.");
            previous = value;
        }
        if (chains.Any(value => value.SourceTimestampUtc > value.AvailableAtUtc ||
                value.Strikes is null || value.Strikes.Any(strike =>
                    strike.Strike <= 0m || strike.CallOpenInterest < 0m ||
                    strike.PutOpenInterest < 0m)) ||
            chains.GroupBy(value => (value.UnderlyingSymbol,
                    value.ExpiryDate, value.AvailableAtUtc))
                .Any(group => group.Count() > 1) ||
            chains.Any(value => value.UnderlyingSymbol.Length == 0) &&
            chains.Any(value => value.UnderlyingSymbol.Length > 0))
            throw new ArgumentException("Replay option-chain snapshots are invalid or ambiguous.");
    }

    private sealed class Position(HistoricalReplayCandidate candidate,
        DateTimeOffset entryAtUtc, decimal entryPrice, decimal stopPrice,
        decimal targetPrice, DateTimeOffset deadlineUtc, decimal latestPrice,
        string exchangeCode, string entryPriceSource)
    {
        public HistoricalReplayCandidate Candidate { get; } = candidate;
        public int RemainingQuantity { get; set; } = candidate.Quantity;
        public int AddOnQuantity { get; set; }
        public decimal? AddOnPrice { get; set; }
        public DateTimeOffset? AddOnAt { get; set; }
        public int TotalQuantity => Candidate.Quantity + AddOnQuantity;
        public decimal EntryCostAllocated { get; set; }
        public DateTimeOffset EntryAtUtc { get; } = entryAtUtc;
        public decimal BaseEntryPrice { get; } = entryPrice;
        public decimal EntryPrice => AddOnPrice is { } addOnPrice
            ? (BaseEntryPrice * Candidate.Quantity +
                addOnPrice * AddOnQuantity) / TotalQuantity
            : BaseEntryPrice;
        public decimal InitialStopPrice { get; } = stopPrice;
        public decimal StopPrice { get; set; } = stopPrice;
        public decimal TargetPrice { get; } = targetPrice;
        public DateTimeOffset DeadlineUtc { get; } = deadlineUtc;
        public DateTimeOffset LastQuoteAtUtc { get; set; } = entryAtUtc;
        public DateTimeOffset? ExitTriggeredAtUtc { get; set; }
        public decimal LatestPrice { get; set; } = latestPrice;
        public string EntryPriceSource { get; } = entryPriceSource;
        public string ExchangeCode { get; } = exchangeCode;
        public decimal HighestObservedPrice { get; set; } = latestPrice;
        public decimal HighestDecisionPrice { get; set; } = latestPrice;
        public decimal LowestObservedPrice { get; set; } = latestPrice;
        public string ExitReason { get; set; } = "TimeExit";
        public bool Unpriced { get; set; }
    }
}
