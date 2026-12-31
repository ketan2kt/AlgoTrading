using System.Text.Json;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record HistoricalMarketOptionExitSettings(TimeOnly ForcedExit,
    bool PartialEnabled, bool TargetExtensionEnabled, bool InvalidationEnabled,
    decimal MinimumReversalStrength, int RequiredReversalEvidence,
    bool ProtectProfitableReversals, decimal ReversalLockFraction,
    int MaximumOptionAgeSeconds, int MaximumUnderlyingAgeSeconds, int CandleIntervalSeconds,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool DifferentiatedRunnerEnabled = false);

// Offline wrapper around the same normal-session option position policies used
// by MultiMarketPaperTradingService. LTP drives paper decisions; the runner
// prices a later modeled sale from bid, never treating LTP as an executable bid.
public sealed class HistoricalMarketOptionPositionPolicy(
    IHistoricalReplayPortfolioPolicy entryPolicy, string market, string underlyingSymbol,
    HistoricalMarketOptionExitSettings settings,
    IReadOnlyList<NiftyOptionContractCandidate> contracts) : IHistoricalReplayPortfolioPolicy
{
    private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);
    private readonly HistoricalReplayBarProjection barProjection = new(underlyingSymbol, settings.CandleIntervalSeconds, true);
    private HistoricalReplayFrame? invalidationFrame;
    private (DateTimeOffset Entry, Direction? Direction, HistoricalReplayQuote? Underlying) invalidationPosition;
    private UnderlyingTrendInvalidationResult? invalidationResult;
    public string CodeVersion => entryPolicy.CodeVersion + "/market-option-exit-v13/" + DifferentiatedRunnerPolicy.Version;
    public bool ProductionPolicyParityVerified => entryPolicy.ProductionPolicyParityVerified && settings.CandleIntervalSeconds is 60 or 300;
    public string? ObservedInputClockVersion => entryPolicy.ObservedInputClockVersion;
    public string ConfigurationManifest => entryPolicy.ConfigurationManifest + "|marketExit=" +
        JsonSerializer.Serialize(new { market, underlyingSymbol, settings,
            Contracts = contracts.OrderBy(value => value.TradingSymbol, StringComparer.Ordinal)
                .Select(value => new { value.TradingSymbol, value.TickSize, value.LotSize }) });

    public IReadOnlyList<HistoricalReplayCandidate> Evaluate(HistoricalReplayPortfolioFrame frame) =>
        entryPolicy.Evaluate(frame);

    public HistoricalReplayCandidate? AssessDeferredEntry(HistoricalReplayPortfolioFrame frame,
        HistoricalReplayCandidate pending, HistoricalReplayQuote optionQuote) =>
        entryPolicy.AssessDeferredEntry(frame, pending, optionQuote);

    public IReadOnlyList<HistoricalReplayStopUpdate> EvaluateStopUpdates(HistoricalReplayPortfolioFrame frame)
    {
        var updates = new List<HistoricalReplayStopUpdate>();
        foreach (var position in Positions(frame))
        {
            if (!TryMark(frame, position, out var price)) continue;
            var plan = Plan(position);
            var stop = MarketOptionPositionPolicy.ProtectedStop(Direction.Buy,
                position.EntryPrice, Risk(position), Favourable(position, price),
                position.StopPrice, position.Quantity, plan, market == "sensex" ? "BSE" : "NSE",
                RunnerEligible(frame, position), contracts.Single(x => x.TradingSymbol == position.Symbol).TickSize);
            var reversal = Reversal(frame, position, price, stop);
            if (reversal.Stop > position.StopPrice)
                updates.Add(new(position.Symbol, frame.Market.AvailableAtUtc, reversal.Stop));
        }
        return updates;
    }

    public bool ShouldExtendTarget(HistoricalReplayPortfolioFrame frame,
        HistoricalReplayOpenPosition position)
    {
        var clock = frame.Market.ObservedEvaluation?.UnderlyingClockFor(underlyingSymbol, continuation: true) ??
            frame.Market.ObservedEvaluation?.UnderlyingClockFor(underlyingSymbol);
        if (!Positions(frame).Any(value => value.Symbol == position.Symbol) ||
            !TryMark(frame, position, out var price) ||
            (clock is null ? !TryUnderlying(frame, out _) : !clock.IsFresh(settings.MaximumUnderlyingAgeSeconds))) return false;
        var reversal = Reversal(frame, position, price, position.StopPrice);
        return price > position.StopPrice && !reversal.ShouldExit && !reversal.ProtectProfit &&
            settings.TargetExtensionEnabled && DifferentiatedRunnerPolicy.AllowsTargetExtension(
                MarketOptionPositionPolicy.AllowsTargetExtension(position.Strategy),
                settings.DifferentiatedRunnerEnabled && Invalidation(frame, position).RunnerStructureIntact) &&
            (RunnerEligible(frame, position) || MarketOptionPositionPolicy.FreshContinuation(Bars(frame, false, "continuation-candles"), position.UnderlyingDirection!.Value,
                clock?.EvaluatedAt ?? frame.Market.AvailableAtUtc, clock?.ReceivedAt ??
                    frame.Market.LatestQuotes.GetValueOrDefault(underlyingSymbol)?.SourceReceivedAtUtc ??
                    frame.Market.LatestQuotes.GetValueOrDefault(underlyingSymbol)?.AvailableAtUtc ?? DateTimeOffset.MinValue,
                settings.CandleIntervalSeconds, settings.MaximumUnderlyingAgeSeconds));
    }

    public IReadOnlyList<HistoricalReplayExitRequest> EvaluateExits(HistoricalReplayPortfolioFrame frame)
    {
        var requests = new List<HistoricalReplayExitRequest>();
        foreach (var position in Positions(frame))
        {
            if (!TryMark(frame, position, out _)) continue;
            var reason = Decision(frame, position).ExitReason;
            if (reason is not null) requests.Add(new(position.Symbol, frame.Market.AvailableAtUtc, reason));
        }
        return requests;
    }

    public IReadOnlyList<HistoricalReplayPartialExit> EvaluatePartialExits(HistoricalReplayPortfolioFrame frame) =>
        Positions(frame).Where(value => TryMark(frame, value, out _))
            .Select(value => (Position: value, Decision: Decision(frame, value)))
            .Where(value => value.Decision.PartialQuantity > 0)
            .Select(value => new HistoricalReplayPartialExit(value.Position.Symbol,
                frame.Market.AvailableAtUtc, value.Decision.PartialQuantity, "PartialProfit")).ToArray();

    private MarketOptionPositionDecision Decision(HistoricalReplayPortfolioFrame frame,
        HistoricalReplayOpenPosition position)
    {
        if (!TryMark(frame, position, out var price)) return new(null, 0);
        var reversal = Reversal(frame, position, price, position.StopPrice);
        var failed = false;
        if (TryUnderlying(frame, out var underlying) &&
            FailedSetupExitPolicy.IsAdverseCandidate(position.EntryPrice, price, Risk(position),
                Favourable(position, price), position.EntryAtUtc, frame.Market.EvaluationAtUtc))
            failed = FailedSetupExitPolicy.EvaluateForMarket(market, position.Strategy, position.UnderlyingDirection!.Value,
                position.EntryPrice, price, Risk(position), Favourable(position, price),
                position.EntryAtUtc, frame.Market.EvaluationAtUtc, underlying,
                frame.Market.LatestQuotes[underlyingSymbol].SourceReceivedAtUtc ?? frame.Market.LatestQuotes[underlyingSymbol].AvailableAtUtc,
                Bars(frame, true, "failed-setup-candles").TakeLast(30).ToArray(), settings.CandleIntervalSeconds,
                settings.MaximumUnderlyingAgeSeconds).ShouldExit;
        var forced = TimeOnly.FromDateTime(frame.Market.EvaluationAtUtc.ToOffset(IndiaOffset).DateTime)
            >= settings.ForcedExit;
        return MarketOptionPositionPolicy.Decide(Direction.Buy, price, position.EntryPrice,
            position.StopPrice, position.TargetPrice, Risk(position), position.Quantity,
            position.LotSize!.Value, Plan(position), false, reversal.ShouldExit, failed,
            ShouldExtendTarget(frame, position), forced, settings.PartialEnabled,
            position.Quantity != position.OriginalQuantity);
    }

    private (bool ShouldExit, bool ProtectProfit, decimal Stop) Reversal(
        HistoricalReplayPortfolioFrame frame, HistoricalReplayOpenPosition position,
        decimal price, decimal stop)
    {
        var invalidation = Invalidation(frame, position);
        var contract = contracts.Single(value => value.TradingSymbol == position.Symbol);
        return MarketOptionPositionPolicy.Reversal(market, invalidation, Direction.Buy,
            position.EntryPrice, price, stop, settings.ProtectProfitableReversals,
            settings.ReversalLockFraction, contract.TickSize);
    }

    private bool RunnerEligible(HistoricalReplayPortfolioFrame frame, HistoricalReplayOpenPosition position)
    {
        if (!TryMark(frame, position, out var price)) return false;
        var invalidation = Invalidation(frame, position);
        return DifferentiatedRunnerPolicy.Eligible(settings.DifferentiatedRunnerEnabled && settings.TargetExtensionEnabled &&
            DifferentiatedRunnerPolicy.AllowsTargetExtension(
                MarketOptionPositionPolicy.AllowsTargetExtension(position.Strategy), invalidation.RunnerStructureIntact),
            position.OriginalQuantity, position.Quantity, position.Quantity < position.OriginalQuantity,
            !invalidation.ShouldExit && invalidation.RunnerStructureIntact,
            Risk(position) > 0m ? (price - position.EntryPrice) / Risk(position) : 0m);
    }

    private UnderlyingTrendInvalidationResult Invalidation(HistoricalReplayPortfolioFrame frame,
        HistoricalReplayOpenPosition position)
    {
        var key = (position.EntryAtUtc, position.UnderlyingDirection, frame.Market.LatestQuotes.GetValueOrDefault(underlyingSymbol));
        if (ReferenceEquals(invalidationFrame, frame.Market) && invalidationPosition == key && invalidationResult is not null)
            return invalidationResult;
        invalidationFrame = frame.Market;
        invalidationPosition = key;
        var clock = frame.Market.ObservedEvaluation?.UnderlyingClockFor(underlyingSymbol);
        return invalidationResult = settings.InvalidationEnabled &&
            (clock is null ? TryUnderlying(frame, out _) : clock.IsFresh(settings.MaximumUnderlyingAgeSeconds))
            ? MarketOptionPositionPolicy.Invalidation(Bars(frame, true, "invalidation-candles"),
                position.UnderlyingDirection!.Value, position.EntryAtUtc, clock?.EvaluatedAt ?? frame.Market.AvailableAtUtc,
                settings.CandleIntervalSeconds, settings.MaximumUnderlyingAgeSeconds,
                settings.MinimumReversalStrength, settings.RequiredReversalEvidence)
            : new UnderlyingTrendInvalidationResult(false, 0m, []);
    }

    private IEnumerable<HistoricalReplayOpenPosition> Positions(HistoricalReplayPortfolioFrame frame) =>
        frame.OpenPositions.Where(value => value.Symbol.StartsWith(underlyingSymbol, StringComparison.Ordinal) &&
            value.UnderlyingDirection is not null && value.Quantity > 0 && value.LotSize is > 0 &&
            value.InitialStopPrice > 0m && value.InitialStopPrice < value.EntryPrice &&
            value.InitialTargetPrice > value.EntryPrice &&
            !value.Strategy.StartsWith("Hero Zero|", StringComparison.Ordinal) &&
            !value.Strategy.StartsWith("Expansion Pair|", StringComparison.Ordinal) &&
            contracts.Any(contract => contract.TradingSymbol == value.Symbol && contract.TickSize > 0m));

    private StrategyPriceBar[] Bars(HistoricalReplayPortfolioFrame frame, bool currentSession, string? series = null) =>
        series is not null && frame.Market.ObservedEvaluation?.BarsFor(underlyingSymbol, series) is { } exact
            ? exact.Select(x => new StrategyPriceBar(x.OpenTimeUtc, x.Open, x.High, x.Low, x.Close)).ToArray()
            : barProjection.Get(frame.Market, currentSession);

    private bool TryMark(HistoricalReplayPortfolioFrame frame,
        HistoricalReplayOpenPosition position, out decimal price)
    {
        price = 0m;
        if (!frame.Market.LatestQuotes.TryGetValue(position.Symbol, out var quote) ||
            quote.AvailableAtUtc < position.EntryAtUtc || quote.AvailableAtUtc > frame.Market.AvailableAtUtc ||
            !quote.IsFreshAsOf(frame.Market.AvailableAtUtc, TimeSpan.FromSeconds(settings.MaximumOptionAgeSeconds)))
            return false;
        price = quote.LastPrice;
        return price > 0m;
    }

    private bool TryUnderlying(HistoricalReplayPortfolioFrame frame, out decimal price)
    {
        price = 0m;
        if (!frame.Market.LatestQuotes.TryGetValue(underlyingSymbol, out var quote) ||
            quote.AvailableAtUtc > frame.Market.AvailableAtUtc ||
            !quote.IsFreshAsOf(frame.Market.AvailableAtUtc, TimeSpan.FromSeconds(settings.MaximumUnderlyingAgeSeconds)))
            return false;
        price = quote.LastPrice;
        return price > 0m;
    }

    private static decimal Risk(HistoricalReplayOpenPosition position) =>
        MarketOptionPositionPolicy.InitialRisk(position.EntryPrice, position.InitialStopPrice);
    private static decimal Favourable(HistoricalReplayOpenPosition position, decimal price) =>
        Math.Max(position.EntryPrice, Math.Max(position.HighestDecisionPrice, price));
    private ProfessionalExitPlan Plan(HistoricalReplayOpenPosition position) =>
        MarketOptionPositionPolicy.ExitPlan(market, position.Strategy);
}
