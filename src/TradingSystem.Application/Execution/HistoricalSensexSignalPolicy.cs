using System.Text.Json;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record HistoricalSensexEntrySettings(TimeOnly EntryStart, TimeOnly EntryCutoff,
    TimeOnly ForcedExit, int Lots, int IntervalSeconds, decimal StopPercent,
    int MaximumOptionAgeSeconds);

public sealed record HistoricalSensexSignalDecision(
    IReadOnlyList<HistoricalReplayCandidate> Candidates, string Outcome);

// Counterfactual normal Sensex discovery on an as-of clock. Every mathematical
// policy is the production policy; no original trade is used as a candidate.
// The prior-session thesis must be supplied when it existed in production.
public sealed class HistoricalSensexSignalPolicy(Guid underlyingInstrumentId,
    DateOnly tradingDate, string futuresSymbol, HistoricalSensexEntrySettings settings,
    IReadOnlyList<NiftyOptionContractCandidate> contracts,
    PersistentDirectionalThesisV1? priorSessionThesis = null) : IHistoricalReplayPortfolioPolicy
{
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);
    private readonly object thesisCacheGate = new();
    private StrategyPriceBar[] cachedThesisBars = [];
    private SensexFutureVolumeBar[] cachedThesisVolumes = [];
    private PersistentDirectionalThesisV1? cachedThesis;
    private SensexContinuationHold? continuationHold;
    public bool ProductionPolicyParityVerified => settings.IntervalSeconds is 60 or 300;
    public string? ObservedInputClockVersion => HistoricalObservedEvaluation.ClockVersion;
    public string CodeVersion => "sensex-normal-entry-v10-causal-profitable-reset/" + SensexStalledTrendEntryPolicy.Version +
        "/" + SensexWeakRetryEntryPolicy.Version + "/" + SensexMaturePullbackConfirmationPolicy.Version +
        "/" + OptionRiskBudgetPolicy.Version + "/" + SensexEntrySelectionPolicy.Version +
        "/" + MorningOpeningContextPolicy.Version + "/" + SensexContinuationEntryPolicy.Version + "/" + SensexBreakoutAtFill.Version;
    public string ConfigurationManifest => JsonSerializer.Serialize(new
    {
        underlyingInstrumentId, tradingDate, futuresSymbol, settings, priorSessionThesis,
        Contracts = contracts.OrderBy(value => value.TradingSymbol, StringComparer.Ordinal)
    });

    public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) =>
        EvaluateDetailed(frame).Candidates;

    public HistoricalSensexSignalDecision EvaluateDetailed(HistoricalReplayPortfolioFrame frame)
    {
        var now = frame.Market.EvaluationAtUtc;
        if (frame.Market.ObservedEvaluation?.AllowsEntry("SENSEX") == false) return new([], "OtherEngineClock");
        var local = frame.Market.EvaluationAtUtc.ToOffset(IndiaOffset);
        var time = TimeOnly.FromDateTime(local.DateTime);
        if (DateOnly.FromDateTime(local.DateTime) != tradingDate || settings.Lots <= 0 ||
            !IndexEntryWindowPolicy.AllowsEntry(time, settings.EntryStart, settings.EntryCutoff)) return new([], "EntryWindow");
        var session = frame.Market.CompletedBars.Where(value => value.Symbol == "SENSEX" &&
                value.IntervalSeconds == settings.IntervalSeconds && value.AvailableAtUtc <= now &&
                DateOnly.FromDateTime(value.OpenTimeUtc.ToOffset(IndiaOffset).DateTime) == tradingDate)
            .OrderBy(value => value.OpenTimeUtc).ToArray();
        if (session.Length < 12 || (frame.Market.ObservedEvaluation is null ? session[^1].AvailableAtUtc != now :
            now < session[^1].AvailableAtUtc || now - session[^1].AvailableAtUtc >= TimeSpan.FromSeconds(settings.IntervalSeconds))) return new([], "CompletedCandles");
        var bars = session.Select(ToBar).ToArray();
        var futures = frame.Market.CompletedBars.Where(value => value.Symbol == futuresSymbol &&
                value.IntervalSeconds == settings.IntervalSeconds && value.AvailableAtUtc <= now &&
                DateOnly.FromDateTime(value.OpenTimeUtc.ToOffset(IndiaOffset).DateTime) == tradingDate)
            .OrderBy(value => value.OpenTimeUtc).ToArray();
        var confirmation = Confirmation(session, futures);
        if (!confirmation.Ready) return new([], "FuturesConfirmation");
        if (frame.Market.ObservedEvaluation is not null)
        {
            if (observedLastEvaluated == session[^1].OpenTimeUtc) return new([], "AlreadyEvaluated");
            observedLastEvaluated = session[^1].OpenTimeUtc;
        }
        var fast = TechnicalIndicators.ExponentialMovingAverage(bars.Select(value => value.Close).ToArray(), 9);
        var slow = TechnicalIndicators.ExponentialMovingAverage(bars.Select(value => value.Close).ToArray(),
            Math.Min(21, bars.Length));
        var state = MarketStateRouterV2.Analyze(bars, confirmation.Vwap, fast, slow);
        var lifecycle = SensexSetupLifecyclePolicy.Evaluate(bars);
        var momentum = IndexMomentumBreakoutPolicy.Evaluate(session.Select(value =>
            new Candle(CandleId(value.OpenTimeUtc), underlyingInstrumentId, value.OpenTimeUtc,
                value.IntervalSeconds, value.Open, value.High, value.Low, value.Close,
                value.Volume, "HistoricalReplay", value.OpenInterest)).ToArray());
        var thesis = ReconstructThesis(bars, futures);
        var previous = frame.Market.CompletedBars.Where(value => value.Symbol == "SENSEX" &&
                value.IntervalSeconds == settings.IntervalSeconds && value.OpenTimeUtc < bars[0].OpenTimeUtc)
            .OrderByDescending(value => value.OpenTimeUtc).Take(2500)
            .GroupBy(value => DateOnly.FromDateTime(value.OpenTimeUtc.ToOffset(IndiaOffset).DateTime))
            .OrderByDescending(value => value.Key).Take(5).SelectMany(value => value)
            .OrderBy(value => value.OpenTimeUtc).Select(ToBar).ToArray();
        var selection = SensexEntrySelectionPolicy.Evaluate(new(momentum.Direction,
            momentum.Confidence, "Index momentum breakout", momentum.Reasons), bars,
            lifecycle, thesis, state, confirmation.Vwap, fast, slow, frame.OpenPositions.Count > 0,
            s=>SensexEntryOpportunityReadiness.Assess(s,bars,previous,lifecycle,confirmation.Vwap,settings.IntervalSeconds,now));
        if (selection.Candidate.Direction is not { } direction) return new([], "NoSignal");
        if (settings.IntervalSeconds == 60 && SensexContinuationEntryPolicy.BlocksRetry(
            continuationHold, selection.Candidate.Strategy, direction, bars))
            return new([], SensexContinuationEntryPolicy.Waiting);
        if (!selection.Supplemental && (lifecycle.Direction != direction ||
            !SensexSetupLifecyclePolicy.AllowsChampionEntry(lifecycle))) return new([], "SetupLifecycle");
        var atr = Atr(session.TakeLast(15).ToArray());
        if (atr <= 0m) return new([], "AtrUnavailable");
        var adaptive = SensexAdaptiveSetupPolicy.Assess(bars, direction, atr,
            Math.Abs(bars[0].Open - bars[0].Close) > atr);
        if (!selection.Supplemental && !SensexAdaptiveSetupPolicy.AllowsMomentumEntry(adaptive)) return new([], "AdaptiveSetup");
        var openingBars = bars.Take(3).ToArray();
        var high = openingBars.Max(value => value.High);
        var low = openingBars.Min(value => value.Low);
        var structure = MarketStructureQualityAnalyzer.Analyze(bars, direction, bars[^1].Close,
            confirmation.Vwap, atr / bars[^1].Close * 100m, high, low);
        if (!NiftyPreQuoteEntryGatePolicy.Evaluate(time, bars, previous, direction, structure,
                MultiTimeframeDecisionPolicy.Analyze(bars, direction, high, low),
                settings.IntervalSeconds, atr, high, low,
                strategy: selection.Candidate.Strategy).Permitted) return new([], "PreQuoteGate");
        if (!OptionOpenInterestEntryPolicy.Evaluate(direction, bars[^1].Close, atr,
                frame.LatestOptionChain?.Strikes ?? [], frame.PreviousOptionChain?.Strikes ?? []).Permitted) return new([], "OptionOpenInterest");
        var priorSame = frame.ClosedTrades.Where(value => IsSide(value.Symbol, direction))
            .OrderByDescending(value => value.ExitAtUtc).FirstOrDefault();
        var priorExit = priorSame?.ExitAtUtc;
        if (priorSame is not null && !Specialty(priorSame.Strategy) &&
            !SensexFullStopReentryPolicy.AllowsEntry(now, priorExit,
                priorSame.ExitReason is "ObservedStop" or "PolicyStop" ? "StopLossHit" : priorSame.ExitReason,
                priorSame.NetPnl, priorSame.EntryPrice, priorSame.Quantity, settings.StopPercent)) return new([], "FullStopReentry");
        if (selection.PersistentDirectional &&
            !SensexMorningThesisReentryPolicy.AllowsEntry(time, true, priorExit)) return new([], "MorningThesisReentry");
        var persistent = selection.PersistentDirectional ||
            ProfessionalTradeFramework.Map(state) == ProfessionalTradeRegime.Directional;
        if (!StructuralReentryPolicy.EvaluateSensex(bars, direction, priorExit, persistent,
                selection.PersistentDirectional && priorSame is { NetPnl: > 0 } && !Specialty(priorSame.Strategy)
                    ? priorSame.EntryAtUtc : null, settings.IntervalSeconds).Permitted) return new([], "StructuralReentry");
        var sessionOpen = new DateTimeOffset(tradingDate.ToDateTime(SensexStalledTrendEntryPolicy.CashSessionOpen),
            IndiaOffset);
        var priorRegular = frame.ClosedTrades.Where(value => IsSide(value.Symbol, direction) &&
                !Specialty(value.Strategy) && !value.IsPartialExit && value.ExitAtUtc >= sessionOpen && value.ExitAtUtc <= now)
            .OrderByDescending(value => value.ExitAtUtc).FirstOrDefault();
        if (SensexFailedSetupReentryPolicy.Blocks(now, priorRegular?.ExitAtUtc,
                priorRegular?.ExitReason, priorRegular?.NetPnl, state, direction))
            return new([], SensexFailedSetupReentryPolicy.Rejection);
        var retry = SensexWeakRetryEntryPolicy.Evaluate(bars, direction, sessionOpen, now, settings.IntervalSeconds,
            priorRegular?.ExitAtUtc, priorRegular?.ExitReason, priorRegular?.NetPnl, state);
        if (!retry.Permitted) return new([], retry.Rejection!);
        var stalled = SensexStalledTrendEntryPolicy.Evaluate(selection.PersistentDirectional,
            bars, direction, sessionOpen, now, settings.IntervalSeconds);
        if (!stalled.Permitted) return new([], stalled.Rejection!);
        var opposite = frame.ClosedTrades.Where(value => !IsSide(value.Symbol, direction))
            .OrderByDescending(value => value.ExitAtUtc).Select(value => (DateTimeOffset?)value.ExitAtUtc)
            .FirstOrDefault();
        if (!DirectionFlipCooldownPolicy.Evaluate(opposite, now).Permitted) return new([], "DirectionFlipCooldown");
        var contract = Select(contracts, tradingDate, direction, bars[^1].Close,
            ProfessionalTradeFramework.Map(state) == ProfessionalTradeRegime.Directional ? 1 : 0);
        if (contract is null || contract.LotSize <= 0 || contract.TickSize <= 0m ||
            frame.OpenPositions.Any(value => value.Symbol == contract.TradingSymbol)) return new([], "ContractSelection");
        var dte = contract.ExpiryDate.DayNumber - tradingDate.DayNumber;
        if (!selection.Supplemental && !SensexAdaptiveSetupPolicy.EvaluateEvidenceGate(adaptive,
                time, dte, selection.Candidate.Confidence,
                rolledFromSameDayExpiry: IsSameDayExpiryRoll(contracts, tradingDate, direction))
                .Permitted) return new([], "EvidenceGate");
        var professional = new ProfessionalTradeAssessmentInput("sensex",
            selection.PersistentDirectional ? ProfessionalTradeRegime.Directional : ProfessionalTradeFramework.Map(state),
            selection.Candidate.Confidence, confirmation.RelativeVolume, adaptive.RoomToOpposingLevelAtr,
            null, null, null, dte, null, null, 0m, frame.PortfolioOpenPositions.Any(value =>
                value.Symbol.StartsWith("NIFTY", StringComparison.Ordinal) && IsSide(value.Symbol, direction)),
            0, selection.Supplemental || adaptive.Setup == "ContinuationOrRetest");
        return new([new(contract.TradingSymbol, frame.Market.AvailableAtUtc, selection.Candidate.Strategy,
            selection.Candidate.Confidence, checked(contract.LotSize * settings.Lots))
        {
            LotSize = contract.LotSize, UnderlyingDirection = direction, ContractExpiryDate = contract.ExpiryDate,
            EntryOpportunity = selection.Opportunity,
            SensexResumptionBreak = SensexBreakoutAtFill.Freeze(selection.Candidate.Strategy, direction, bars, settings.IntervalSeconds),
            StrategyDecisionAtUtc = now, RequiresDeferredQuoteAdmission = true, TriggerOnLastPrice = true,
            DeferredSensexProfessionalContext = professional,
            MaximumAdmissionQuoteDelaySeconds = settings.MaximumOptionAgeSeconds,
            PlannedExitAtUtc = new DateTimeOffset(tradingDate.ToDateTime(settings.ForcedExit), IndiaOffset).ToUniversalTime()
        }], "Candidate");
    }

    private DateTimeOffset? observedLastEvaluated;
    public HistoricalReplayCandidate? AssessDeferredEntry(HistoricalReplayPortfolioFrame frame,
        HistoricalReplayCandidate pending, HistoricalReplayQuote optionQuote)
    {
        // On a recorded synchronous paper fill the execution clock is already
        // known. Reject at admission too so the comparison unlocks replacement
        // trades only when the two strategies actually diverge.
        if (pending.SensexResumptionBreak is { } breakout &&
            frame.Market.ObservedEvaluation?.Clocks.Where(c => c.Market == "SENSEX")
                .SelectMany(c => c.ExecutionClocks).LastOrDefault(c => c.Symbol == pending.Symbol && c.Kind == "Entry")
                is { SensexSpot: { } sample } clock && breakout.Lost(sample.Quote, clock.AtUtc)) return null;
        if (!EntryOpportunityPolicy.AllowsReplayExecution(pending.EntryOpportunity,frame.Market,"SENSEX",pending.Symbol) ||
            !pending.RequiresDeferredQuoteAdmission || pending.DeferredSensexProfessionalContext is not { } context ||
            !optionQuote.IsFreshAsOf(frame.Market.AvailableAtUtc, TimeSpan.FromSeconds(settings.MaximumOptionAgeSeconds)) ||
            pending.Symbol != optionQuote.Symbol || frame.Market.ObservedEvaluation is null && optionQuote.AvailableAtUtc <= pending.DecidedAtUtc ||
            optionQuote.AvailableAtUtc - pending.DecidedAtUtc > TimeSpan.FromSeconds(settings.MaximumOptionAgeSeconds) ||
            optionQuote.BidPrice is not > 0m || optionQuote.OfferPrice is not > 0m ||
            optionQuote.BidPrice > optionQuote.OfferPrice || frame.OpenPositions.Any(value => value.Symbol == pending.Symbol))
            return null;
        var contract = contracts.SingleOrDefault(value => value.TradingSymbol == pending.Symbol);
        if (contract is null) return null;
        var quote = new GrowwQuote(optionQuote.LastPrice, optionQuote.AvailableAtUtc.ToUnixTimeMilliseconds(),
            optionQuote.BidPrice, null, optionQuote.OfferPrice, null, optionQuote.Volume, optionQuote.OpenInterest, null);
        var admission = SensexOptionAdmissionPolicy.Evaluate(new(quote, settings.StopPercent,
            contract.TickSize, contract.LotSize, context));
        var sizing = OptionRiskBudgetPolicy.Size(admission.Entry, admission.Stop,
            contract.LotSize, pending.Quantity / contract.LotSize, "BSE");
        if (!admission.Permitted || sizing.Quantity == 0) return null;
        if (settings.IntervalSeconds == 60 && pending.Strategy == DirectionalParticipationPolicy.SensexStrategy &&
            pending.UnderlyingDirection is { } side)
        {
            var decisionAt = pending.StrategyDecisionAtUtc ?? pending.DecidedAtUtc;
            var bars = frame.Market.CompletedBars.Where(b => b.Symbol == "SENSEX" && b.IntervalSeconds == 60 &&
                    b.AvailableAtUtc <= decisionAt && b.AvailableAtUtc > decisionAt.AddMinutes(-31))
                .OrderBy(b => b.OpenTimeUtc).Select(ToBar).ToArray();
            if (SensexContinuationEntryPolicy.Assess(pending.Strategy, side, bars,
                quote.BidPrice, quote.OfferPrice, admission.Stop, sizing.Quantity) is { } hold)
            {
                continuationHold = hold;
                return null;
            }
        }
        return pending with
        {
            Quantity = sizing.Quantity,
            DecidedAtUtc = optionQuote.AvailableAtUtc, PlannedStopPrice = admission.Stop,
            PlannedTargetPrice = admission.Target, RequiresDeferredQuoteAdmission = false,
            DeferredSensexProfessionalContext = null
        };
    }

    // Memoize only an identical causal prefix, never an unqualified "last state".
    // Backward clocks, corrected candles and late/revised futures volumes rebuild
    // from the original prior thesis. Portfolio state is deliberately not cached.
    private PersistentDirectionalThesisV1? ReconstructThesis(StrategyPriceBar[] bars,
        HistoricalReplayBar[] futures)
    {
        var volumes = futures.Where(value => value.OpenTimeUtc <= bars[^1].OpenTimeUtc)
            .Select(value => new SensexFutureVolumeBar(value.OpenTimeUtc, value.Volume)).ToArray();
        lock (thesisCacheGate)
        {
            var canExtend = cachedThesisBars.Length >= 12 && bars.Length >= cachedThesisBars.Length &&
                bars.Take(cachedThesisBars.Length).SequenceEqual(cachedThesisBars) &&
                volumes.TakeWhile(value => value.OpenTimeUtc <= cachedThesisBars[^1].OpenTimeUtc)
                    .SequenceEqual(cachedThesisVolumes);
            var thesis = canExtend ? cachedThesis : priorSessionThesis;
            var first = canExtend ? cachedThesisBars.Length + 1 : 12;
            var opening = bars.Take(3).ToArray();
            for (var count = first; count <= bars.Length; count++)
            {
                var prefix = bars.Take(count).ToArray();
                var confirmation = SensexFutureConfirmationPolicy.Evaluate(prefix,
                    volumes.TakeWhile(value => value.OpenTimeUtc <= prefix[^1].OpenTimeUtc).TakeLast(40).ToArray(),
                    settings.IntervalSeconds);
                if (!confirmation.Ready) continue;
                thesis = PersistentDirectionalThesisAnalyzerV1.Analyze(prefix, confirmation.Vwap,
                    opening.Max(value => value.High), opening.Min(value => value.Low), thesis);
            }
            cachedThesisBars = bars.ToArray();
            cachedThesisVolumes = volumes;
            cachedThesis = thesis;
            return thesis;
        }
    }

    private SensexFutureConfirmation Confirmation(HistoricalReplayBar[] session,
        HistoricalReplayBar[] futures) => SensexFutureConfirmationPolicy.Evaluate(session.Select(ToBar).ToArray(),
        futures.Where(value => value.OpenTimeUtc <= session[^1].OpenTimeUtc).TakeLast(40)
            .Select(value => new SensexFutureVolumeBar(value.OpenTimeUtc, value.Volume)).ToArray(), settings.IntervalSeconds);
    private static bool IsSide(string symbol, Direction direction) =>
        symbol.EndsWith(direction == Direction.Buy ? "CE" : "PE", StringComparison.Ordinal);
    private static bool Specialty(string strategy) => strategy.StartsWith("Hero Zero|", StringComparison.Ordinal) ||
        strategy.StartsWith("Expansion Pair|", StringComparison.Ordinal) || strategy.StartsWith("PaperOnly|Pyramid|", StringComparison.Ordinal);
    private static StrategyPriceBar ToBar(HistoricalReplayBar bar) => new(bar.OpenTimeUtc,
        bar.Open, bar.High, bar.Low, bar.Close);
    private Guid CandleId(DateTimeOffset at)
    {
        var bytes = underlyingInstrumentId.ToByteArray();
        BitConverter.GetBytes(at.UtcTicks).CopyTo(bytes, 0);
        bytes[15] = 1;
        return new Guid(bytes);
    }
    private static decimal Atr(HistoricalReplayBar[] bars) => bars.Skip(1).Select((bar, index) =>
        Math.Max(bar.High - bar.Low, Math.Max(Math.Abs(bar.High - bars[index].Close),
            Math.Abs(bar.Low - bars[index].Close)))).DefaultIfEmpty(0m).Average();

    internal static bool IsSameDayExpiryRoll(IReadOnlyList<NiftyOptionContractCandidate> contracts,
        DateOnly date, Direction direction) => contracts.Any(value =>
            value.Type == (direction == Direction.Buy ? InstrumentType.CallOption : InstrumentType.PutOption) &&
            value.TradingSymbol.StartsWith("SENSEX", StringComparison.Ordinal) && value.ExpiryDate == date);

    internal static NiftyOptionContractCandidate? Select(IReadOnlyList<NiftyOptionContractCandidate> contracts,
        DateOnly date, Direction direction, decimal price, int inTheMoneySteps)
    {
        return RegularOptionContractSelector.Select(contracts, "SENSEX", date, direction, price, inTheMoneySteps);
    }
}
