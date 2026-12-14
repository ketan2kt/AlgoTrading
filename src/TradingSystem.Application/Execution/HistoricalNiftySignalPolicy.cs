using TradingSystem.Application.Regime;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Risk;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// This reuses the production's pure regime/strategy/filter components, but is
// deliberately named signal discovery: quote-spread, complete OI history,
// portfolio risk and broker-execution gates are not yet reproducible from the
// old archive. Received-at option-chain OI is used only where present.
public sealed class HistoricalNiftySignalPolicy(
    Guid underlyingInstrumentId,
    string spotSymbol,
    string futuresSymbol,
    DateOnly tradingDate,
    decimal previousClose,
    TimeOnly openingRangeEnd,
    int minimumSpotCandles,
    int minimumFuturesCandles,
    int candleIntervalSeconds,
    int lots,
    IReadOnlyCollection<NiftyOptionContractCandidate> optionContracts,
    NiftyOptionSelectionOptions optionSelection,
    MarketRegimeEngine regimeEngine,
    ITradingStrategy strategy,
    NiftyOptionAdmissionSettings? admissionSettings = null) : IHistoricalReplayPortfolioPolicy
{
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);
    private (DateTimeOffset Candle, string Source)? observedLastEvaluated;
    // Entry decisions use the production-shared feature, timing, structural,
    // quote and risk policies. The discovery-only constructor is not certified.
    public bool ProductionPolicyParityVerified => admissionSettings is not null;
    public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;

    public string CodeVersion => $"nifty-signal-adapter-v24:{strategy.StrategyId}:{strategy.Version}/{EarlyContinuationEntryPolicy.NiftyVersion}/{OptionRiskBudgetPolicy.Version}/{FirstEntryTimingPolicy.Version}/{NiftyFinalEntryTimingPolicy.Version}/{NiftyEntryTrialProfile.Version}/{NiftyOpeningBreakFreshnessPolicy.Version}/{NiftySignalFeaturePolicy.SelectedAdmissionVersion}/{EntryChainConsistencyPolicy.Version}/{NiftyCountertrendEntryPolicy.Version}/{SessionMoveQualityPolicy.Version}/{NiftyMorningEntryQualityPolicy.Version}/{RangeBreakoutRetestStrategy.ChoppyEntryVersion}/{MorningOpeningContextPolicy.Version}";
    public string ConfigurationManifest => System.Text.Json.JsonSerializer.Serialize(new
    {
        EntryOpportunityVersion=EntryOpportunityPolicy.Version,
        spotSymbol, futuresSymbol, tradingDate, previousClose,
        openingRangeEnd, minimumSpotCandles, minimumFuturesCandles,
        candleIntervalSeconds, lots, optionSelection, admissionSettings,
        EntrySelectivityProfile = NiftyEntryTrialProfile.Version,
        EntryQualitySnapshot = NiftySignalFeaturePolicy.SelectedAdmissionVersion,
        EarlyContinuationExtensionAnchor = "CompletedPreTriggerEma",
        EntryChainVersion = EntryChainConsistencyPolicy.Version,
        SessionMoveVersion = SessionMoveQualityPolicy.Version,
        MorningEntryQualityVersion = NiftyMorningEntryQualityPolicy.Version,
        MorningOpeningContextVersion = MorningOpeningContextPolicy.Version,
        EntryTiming = new
        {
            FirstEntryTimingPolicy.Version,
            FinalRevalidationVersion = NiftyFinalEntryTimingPolicy.Version,
            FirstEntryTimingPolicy.MaximumTriggerExtensionAtr,
            FirstEntryTimingPolicy.MaximumImpulseBodyAtr
        },
        Regime = regimeEngine.ConfigurationManifest,
        StrategyConfiguration = strategy.ConfigurationManifest,
        Contracts = optionContracts.OrderBy(value => value.TradingSymbol,
            StringComparer.Ordinal).Select(value => new
        {
            value.TradingSymbol, value.Type, value.ExpiryDate,
            value.StrikePrice, value.LotSize, value.TickSize
        }).ToArray()
    });

    public IReadOnlyList<HistoricalReplayCandidate> Evaluate(
        HistoricalReplayPortfolioFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var asOf = frame.Market.EvaluationAtUtc;
        if (frame.Market.ObservedEvaluation?.AllowsEntry("NIFTY") == false) return [];
        if (DateOnly.FromDateTime(asOf.ToOffset(IndiaOffset).DateTime) != tradingDate ||
            previousClose <= 0m || lots <= 0 || candleIntervalSeconds <= 0)
            return [];
        var indiaTime = TimeOnly.FromDateTime(frame.Market.EvaluationAtUtc.ToOffset(IndiaOffset).DateTime);
        if (admissionSettings is not null &&
            !IndexEntryWindowPolicy.AllowsEntry(indiaTime,
                admissionSettings.EntryWindowStart,
                admissionSettings.EntryCutoff)) return [];
        if (admissionSettings is not null &&
            (!frame.Market.LatestQuotes.TryGetValue(spotSymbol,
                 out var underlyingObservation) ||
             underlyingObservation.LastPrice <= 0m ||
             !underlyingObservation.IsFreshAsOf(frame.Market.AvailableAtUtc, TimeSpan.FromSeconds(
                 admissionSettings.MaximumUnderlyingQuoteAgeSeconds)))) return [];
        var spot = CurrentSession(frame.Market.CompletedBars, spotSymbol);
        var futures = CurrentSession(frame.Market.CompletedBars, futuresSymbol);
        if (spot.Length < Math.Max(2, minimumSpotCandles) ||
            futures.Length < Math.Max(2, minimumFuturesCandles)) return [];
        var latest = spot[^1];
        if (frame.Market.ObservedEvaluation is null ? latest.AvailableAtUtc != asOf :
            asOf < latest.AvailableAtUtc || asOf - latest.AvailableAtUtc >= TimeSpan.FromSeconds(candleIntervalSeconds)) return [];
        var alignedFuture = futures.Where(value => value.OpenTimeUtc <= latest.OpenTimeUtc)
            .ToArray();
        // The production paper path requires two aligned futures candles but
        // does not itself demand an exact-time future candle or a contiguous
        // tail. Keep the decision path identical; archive coverage excludes
        // incomplete sessions before comparison instead of inventing a
        // stricter replay-only trading rule.
        if (alignedFuture.Length < 2) return [];
        if (frame.Market.ObservedEvaluation is not null)
        {
            var identity = (latest.OpenTimeUtc, latest.Source);
            if (observedLastEvaluated == identity) return [];
            observedLastEvaluated = identity;
        }
        var features = NiftySignalFeaturePolicy.Calculate(
            spot.Select(ToStrategyBar).ToArray(),
            alignedFuture.Select(value => new StrategyPriceBar(
                value.OpenTimeUtc, value.Open, value.High, value.Low,
                value.Close, value.Volume)).ToArray(), openingRangeEnd);
        if (features is null) return [];
        var relativeVolume = features.RelativeFuturesVolume;
        var vwap = features.Vwap;
        var fast = features.FastEma;
        var slow = features.SlowEma;
        var atr = features.AtrPercent;
        if (atr <= 0m) return [];
        var openingHigh = features.OpeningRangeHigh;
        var openingLow = features.OpeningRangeLow;
        var sessionId = SessionId(tradingDate);
        var regime = regimeEngine.Evaluate(new MarketRegimeInput(sessionId,
            latest.OpenTimeUtc, latest.Close, previousClose, spot[0].Open,
            openingHigh, openingLow, vwap, fast, slow, atr,
            relativeVolume, 1m, true));
        var recent = spot.TakeLast(30).Select(ToStrategyBar).ToArray();
        var lastCompletedSignal = frame.ClosedTrades
            .OrderByDescending(value => value.DecisionAtUtc)
            .Select(value => (DateTimeOffset?)value.DecisionAtUtc).FirstOrDefault();
        // Production counts every opened position, including still-open ones.
        var tradesByStrategy = frame.ClosedTrades
            .Select(value => value.Strategy)
            .Concat(frame.OpenPositions.Select(value => value.Strategy))
            .GroupBy(value => value, StringComparer.Ordinal)
            .ToDictionary(value => value.Key, value => value.Count(),
                StringComparer.Ordinal);
        var context = new StrategyEvaluationContext(underlyingInstrumentId,
            latest.AvailableAtUtc, latest.Close, openingHigh, openingLow, relativeVolume,
            regime.Regime, regime.DirectionalBias, regime.Confidence,
            regime.TradingPermitted, true, lastCompletedSignal,
            frame.ClosedTrades.Count + frame.OpenPositions.Count)
        {
            RelaxedNiftyEntries = true,
            CandleIntervalSeconds = candleIntervalSeconds,
            Vwap = vwap,
            FastEma = fast,
            SlowEma = slow,
            AtrPercent = atr,
            RecentCandles = recent,
            TradesByStrategyToday = tradesByStrategy,
            MarketStructure = MarketStructureAnalyzer.Analyze(recent)
        };
        var sessionBars = spot.Select(ToStrategyBar).ToArray();
        var previousBars = frame.Market.CompletedBars.Where(b=>b.Symbol==spotSymbol && b.IntervalSeconds==candleIntervalSeconds &&
                b.OpenTimeUtc<spot[0].OpenTimeUtc)
            .GroupBy(b=>DateOnly.FromDateTime(b.OpenTimeUtc.ToOffset(IndiaOffset).DateTime))
            .OrderByDescending(g=>g.Key).Take(5).OrderBy(g=>g.Key).SelectMany(g=>g)
            .OrderBy(b=>b.OpenTimeUtc).Select(ToStrategyBar).ToArray();
        var discovered=strategy.EvaluateDetailed(context);
        var signal = NiftyEntryOpportunityPolicy.Evaluate(context,discovered,sessionBars,previousBars,asOf,
            discovered.Signal is {} selected?strategy.ConfirmedAlternatives(context,selected):[]).Signal;
        if (signal is null && discovered.Signal is null && frame.OpenPositions.Count == 0)
            signal = NiftyEntryOpportunityPolicy.OfferFailedRebound(discovered, context, sessionBars, previousBars, asOf).Signal;
        if (signal is null || !FirstEntryTimingPolicy.Evaluate(recent,
                signal.Direction).Permitted) return [];
        frame.Market.LatestQuotes.TryGetValue(spotSymbol, out var spotQuote);
        if (!NiftyBreakoutRetestStrategy.AllowsCurrentPrice(signal,
                admissionSettings is null ? latest.Close : spotQuote!.LastPrice)) return [];
        var marketState = MarketStateRouterV2.Analyze(recent, vwap, fast, slow);
        var persistentDirection = ProfessionalTradeFramework.Map(marketState) ==
            ProfessionalTradeRegime.Directional;
        var priorSameDirectionExit = frame.ClosedTrades
            .Where(value => signal.Direction == Direction.Buy
                ? value.Symbol.EndsWith("CE", StringComparison.Ordinal)
                : value.Symbol.EndsWith("PE", StringComparison.Ordinal))
            .OrderByDescending(value => value.ExitAtUtc)
            .Select(value => (DateTimeOffset?)value.ExitAtUtc).FirstOrDefault();
        var reentry = NiftyFailedReboundPolicy.CheckReentry(signal, recent, priorSameDirectionExit, persistentDirection);
        if (!reentry.Permitted) return [];
        // Match the production post-selection gate, not the undirected display
        // snapshot used before a strategy signal has been selected.
        var structure = NiftySignalFeaturePolicy.EntryStructure(context, signal);
        var multiTimeframe = MultiTimeframeDecisionPolicy.Analyze(sessionBars,
            signal.Direction, openingHigh, openingLow);
        if (!NiftyPreQuoteEntryGatePolicy.Evaluate(
                TimeOnly.FromDateTime(asOf.ToOffset(IndiaOffset).DateTime),
                sessionBars, previousBars, signal.Direction, structure,
                multiTimeframe, candleIntervalSeconds,
                context.CurrentPrice * atr / 100m,
                openingHigh, openingLow, relaxedNiftyEntries: true,
                applyNiftyMorningQuality: true, strategy: signal.StrategyId,completedRetest:signal.Opportunity?.RetestPattern).Permitted) return [];
        var underlyingRiskDistance = Math.Abs(signal.ProposedEntry -
            signal.ProposedStopLoss);
        if (underlyingRiskDistance <= 0m)
            underlyingRiskDistance = context.CurrentPrice * atr / 100m;
        var currentOi = frame.LatestOptionChain?.Strikes ?? [];
        var priorOi = frame.PreviousOptionChain?.Strikes ?? [];
        if (!OptionOpenInterestEntryPolicy.Evaluate(signal.Direction,
                context.CurrentPrice, underlyingRiskDistance, currentOi,
                priorOi, relaxedNiftyEntries: true).Permitted) return [];
        var strongRegimeAligned = regime.DirectionalBias == signal.Direction &&
            regime.Regime is MarketRegime.GapDownContinuation or
                MarketRegime.GapUpContinuation or MarketRegime.StrongBearishTrend or
                MarketRegime.StrongBullishTrend;
        var entryQuality = PaperEntryQualityPolicy.Evaluate(structure, signal.Direction,
                signal.StrategyId, strongRegimeAligned, regime.Confidence,
                relativeVolume, relaxedNiftyEntries: true, completedBars: sessionBars);
        var entryChain = EntryChainConsistencyPolicy.Evaluate(
            ProfessionalTradeFramework.Map(marketState), entryQuality);
        if (!entryChain.Permitted) return [];

        var strategyId = signal.StrategyId;
        if (admissionSettings is not null)
        {
            // The production adaptive policy is currently called with
            // unbounded counts and zero cooldown. Preserve its other branch:
            // opposing exposure requires the selective-hedge confirmation.
            var hasOpposingExposure = frame.OpenPositions.Any(value =>
                value.UnderlyingDirection is { } direction &&
                direction != signal.Direction);
            if (hasOpposingExposure)
            {
                if (!admissionSettings.SelectiveHedgingEnabled) return [];
                var hedge = SelectiveHedgePolicy.Evaluate(new(
                    true, frame.OpenPositions.Any(value =>
                        value.Strategy.StartsWith("selective-hedge-",
                            StringComparison.Ordinal)),
                    atr, relativeVolume, signal.Confidence, regime.Regime),
                    admissionSettings.HedgeMinimumAtrPercent,
                    admissionSettings.HedgeMinimumRelativeFuturesVolume,
                    admissionSettings.HedgeMinimumSignalConfidence);
                if (!hedge.Approved) return [];
                strategyId = $"selective-hedge-{strategyId}";
            }
        }

        var selection = optionSelection with
        {
            NormalInTheMoneySteps = persistentDirection
                ? Math.Max(1, optionSelection.NormalInTheMoneySteps)
                : optionSelection.NormalInTheMoneySteps
        };
        var contract = NiftyOptionContractSelector.Select(optionContracts,
            signal.Direction,
            admissionSettings is null ? latest.Close : spotQuote!.LastPrice,
            tradingDate, selection);
        if (contract is null || admissionSettings is null &&
            !HistoricalOptionEligibility.HasFreshAsOfPrice(frame.Market,
                contract.TradingSymbol, TimeSpan.FromSeconds(90)))
            return [];
        if (frame.OpenPositions.Any(value =>
                value.Symbol == contract.TradingSymbol)) return [];
        if (admissionSettings is not null)
        {
            var sameDirectionLosses = frame.ClosedTrades
                .OrderByDescending(value => value.ExitAtUtc)
                .TakeWhile(value => value.NetPnl < 0m).Count();
            // Production's Nifty risk state is rebuilt from Nifty signals;
            // other markets are consulted only for the explicit correlated
            // Sensex exposure check below.
            var existingCapital = frame.OpenPositions.Sum(value =>
                value.EntryPrice * value.Quantity);
            var openPnl = frame.OpenPositions.Sum(value =>
                (value.LatestPrice - value.EntryPrice) * value.Quantity);
            var admissionInput = new NiftyOptionAdmissionInput(
                new GrowwQuote(0m, null, null, null, null, null,
                    null, null, null),
                admissionSettings.PermissivePaperExecution,
                admissionSettings.MaximumSpreadPercent,
                admissionSettings.MaximumPremium,
                admissionSettings.MinimumVolume,
                admissionSettings.MinimumOpenInterest,
                tradingDate, contract.ExpiryDate,
                admissionSettings.StopLossPercent,
                admissionSettings.RewardToRiskRatio, contract.TickSize,
                contract.LotSize, lots,
                new ProfessionalTradeAssessmentInput("nifty",
                    entryChain.PlanRegime, signal.Confidence,
                    relativeVolume, structure.RoomToRiskRatio,
                    null, null, null, 0, null, null, 0m,
                    frame.PortfolioOpenPositions.Any(value =>
                        value.Symbol.StartsWith("SENSEX", StringComparison.Ordinal) &&
                        value.Symbol.EndsWith(signal.Direction == Direction.Buy
                            ? "CE" : "PE", StringComparison.Ordinal)),
                    sameDirectionLosses,
                    reentry.NewStructureObserved),
                new PaperPortfolioRiskInput(0m, 0m, contract.LotSize, lots,
                    admissionSettings.MaximumRiskPerTrade,
                    admissionSettings.MaximumCapitalExposure, existingCapital,
                    frame.ClosedTrades.Sum(value => value.NetPnl), openPnl,
                    admissionSettings.MaximumDailyLoss,
                    frame.OpenPositions.Count,
                    admissionSettings.MaximumConcurrentPositions,
                    frame.Controls.NiftyKillSwitch, !frame.Controls.NiftyReconciliationHold, true,
                    !admissionSettings.EnforceDailyLossLimit || frame.Controls.NiftyDailyLossOverride));
            return [new HistoricalReplayCandidate(contract.TradingSymbol,
                frame.Market.AvailableAtUtc, strategyId, signal.Confidence,
                checked(contract.LotSize * lots))
            {
                LotSize = contract.LotSize,
                UnderlyingDirection = signal.Direction,
                SignalRegime = signal.Regime,
                EntryOpportunity = signal.Opportunity,
                ContractExpiryDate = contract.ExpiryDate,
                PlannedExitAtUtc = new DateTimeOffset(
                    tradingDate.ToDateTime(admissionSettings.ForcedExitTime),
                    IndiaOffset).ToUniversalTime(),
                DeferredNiftyAdmission = admissionInput,
                MaximumAdmissionQuoteDelaySeconds = admissionSettings.MaximumOptionQuoteAgeSeconds,
                StrategyDecisionAtUtc = latest.AvailableAtUtc
            }];
        }
        return [new HistoricalReplayCandidate(contract.TradingSymbol, frame.Market.AvailableAtUtc,
            strategyId, signal.Confidence,
            checked(contract.LotSize * lots))
        {
            LotSize = contract.LotSize,
            UnderlyingDirection = signal.Direction,
            SignalRegime = signal.Regime,
            EntryOpportunity = signal.Opportunity,
            ContractExpiryDate = contract.ExpiryDate
        }];
    }

    public HistoricalReplayCandidate? AssessDeferredEntry(
        HistoricalReplayPortfolioFrame frame,
        HistoricalReplayCandidate pending,
        HistoricalReplayQuote optionQuote)
    {
        if (!EntryOpportunityPolicy.AllowsReplayExecution(pending.EntryOpportunity,frame.Market,spotSymbol,pending.Symbol) ||
            admissionSettings is null ||
            !optionQuote.IsFreshAsOf(frame.Market.AvailableAtUtc, TimeSpan.FromSeconds(admissionSettings.MaximumOptionQuoteAgeSeconds)) ||
            pending.DeferredNiftyAdmission is not { } frozen ||
            pending.Symbol != optionQuote.Symbol ||
            frame.Market.ObservedEvaluation is null && optionQuote.AvailableAtUtc <= pending.DecidedAtUtc ||
            optionQuote.AvailableAtUtc - pending.DecidedAtUtc >
                TimeSpan.FromSeconds(admissionSettings.MaximumOptionQuoteAgeSeconds))
            return null;
        var originalDecisionAt = pending.StrategyDecisionAtUtc ?? pending.DecidedAtUtc;
        var revalidation = frame.Market.ObservedEvaluation?.RevalidationFor("NIFTY");
        if (revalidation?.SourceChanged == true) return null;
        var checkedAt = revalidation?.AtUtc ?? frame.Market.EvaluationAtUtc;
        if (NiftyFinalEntryTimingPolicy.RequiresRefresh(originalDecisionAt,
                checkedAt, candleIntervalSeconds) &&
            (pending.UnderlyingDirection is not { } direction ||
             !NiftyFinalEntryTimingPolicy.Evaluate(originalDecisionAt,
                 checkedAt, candleIntervalSeconds,
                 revalidation?.Bars ?? CurrentSession(frame.Market.CompletedBars, spotSymbol)
                     .Select(ToStrategyBar).ToArray(), direction).Permitted)) return null;
        var quote = new GrowwQuote(optionQuote.LastPrice,
            optionQuote.AvailableAtUtc.ToUnixTimeMilliseconds(),
            optionQuote.BidPrice, null, optionQuote.OfferPrice, null,
            optionQuote.Volume, optionQuote.OpenInterest, null);
        var open = frame.OpenPositions;
        var risk = frozen.PortfolioContext with
        {
            ExistingCapitalExposure = open.Sum(value =>
                value.EntryPrice * value.Quantity),
            DailyRealisedPnl = frame.ClosedTrades.Sum(value =>
                value.NetPnl),
            DailyUnrealisedPnl = open.Sum(value =>
                (value.LatestPrice - value.EntryPrice) * value.Quantity),
            OpenPositions = open.Count,
            KillSwitchActive = frame.Controls.NiftyKillSwitch,
            BrokerReconciled = !frame.Controls.NiftyReconciliationHold,
            DailyLossLimitOverridden = !admissionSettings.EnforceDailyLossLimit || frame.Controls.NiftyDailyLossOverride
        };
        var professional = frozen.ProfessionalContext with
        {
            CorrelatedSameDirectionExposure = frame.PortfolioOpenPositions.Any(value =>
                value.Symbol.StartsWith("SENSEX", StringComparison.Ordinal) &&
                value.Symbol.EndsWith(pending.UnderlyingDirection == Direction.Buy
                    ? "CE" : "PE", StringComparison.Ordinal)),
            ConsecutiveSameDirectionLosses = frame.ClosedTrades
                .OrderByDescending(value => value.ExitAtUtc)
                .TakeWhile(value => value.NetPnl < 0m).Count()
        };
        var decision = NiftyOptionAdmissionPolicy.Evaluate(frozen with
        {
            Quote = quote,
            PortfolioContext = risk,
            ProfessionalContext = professional
        });
        return !decision.Approved ? null : pending with
        {
            DecidedAtUtc = optionQuote.AvailableAtUtc,
            Quantity = decision.RiskDecision!.ApprovedQuantity,
            PlannedStopPrice = decision.StopLoss,
            PlannedTargetPrice = decision.Target,
            DeferredNiftyAdmission = null
        };
    }

    private HistoricalReplayBar[] CurrentSession(
        IReadOnlyList<HistoricalReplayBar> bars, string symbol) => bars
        .Where(value => value.Symbol == symbol &&
            value.IntervalSeconds == candleIntervalSeconds &&
            DateOnly.FromDateTime(value.OpenTimeUtc.ToOffset(IndiaOffset).DateTime) ==
                tradingDate)
        .OrderBy(value => value.OpenTimeUtc).ToArray();

    // The current live Nifty decision context passes price bars without spot
    // volume. Keep this adapter identical until both paths change together.
    private static StrategyPriceBar ToStrategyBar(HistoricalReplayBar value) =>
        new(value.OpenTimeUtc, value.Open, value.High, value.Low, value.Close);

    private static Guid SessionId(DateOnly date)
    {
        var bytes = new byte[16];
        BitConverter.GetBytes(date.DayNumber).CopyTo(bytes, 0);
        bytes[15] = 7;
        return new Guid(bytes);
    }
}
