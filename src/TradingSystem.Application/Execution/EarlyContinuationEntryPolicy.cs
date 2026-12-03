using TradingSystem.Application.Strategies;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record EarlyContinuationDecision(Direction? Direction, decimal Confidence,
    decimal Stop, decimal Target, IReadOnlyList<string> Reasons);

/// <summary>
/// Additive entry lane: recognizes the first completed resumption candle after a
/// shallow pullback in an already-established local direction. It does not veto
/// or replace any existing strategy signal.
/// </summary>
public static class EarlyContinuationEntryPolicy
{
    public const string Strategy = "early-pullback-resumption";
    public const string Version = "early-pullback-resumption-v1";
    public const int MinimumBars = 5;
    public const decimal MaximumExtensionAtr = 1.25m;

    public static EarlyContinuationDecision Evaluate(IReadOnlyList<StrategyPriceBar> source,
        decimal vwap = 0m, bool anchorExtensionBeforeTrigger = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Count < MinimumBars)
            return Reject($"Waiting for {MinimumBars} completed bars to establish local direction.");

        var bars = source.TakeLast(12).ToArray();
        if (bars.Any(bar => bar.Close <= 0m || bar.High < bar.Low) ||
            bars.Zip(bars.Skip(1)).Any(pair => pair.Second.OpenTimeUtc <= pair.First.OpenTimeUtc))
            return Reject("Completed-bar sequence is invalid or out of order.");
        var cadence = bars[1].OpenTimeUtc - bars[0].OpenTimeUtc;
        if (cadence <= TimeSpan.Zero || bars.Zip(bars.Skip(1)).Any(pair =>
                pair.Second.OpenTimeUtc - pair.First.OpenTimeUtc != cadence))
            return Reject("A continuous completed-bar sequence is required for the early entry.");

        var closes = bars.Select(bar => bar.Close).ToArray();
        var fast = TechnicalIndicators.ExponentialMovingAverage(closes, Math.Min(3, closes.Length));
        var slow = TechnicalIndicators.ExponentialMovingAverage(closes, Math.Min(5, closes.Length));
        var atr = Atr(bars);
        if (atr <= 0m) return Reject("ATR is unavailable for the early continuation check.");

        Direction direction;
        var net = bars[^1].Close - bars[^4].Close;
        if (fast > slow && net >= .30m * atr) direction = Direction.Buy;
        else if (fast < slow && net <= -.30m * atr) direction = Direction.Sell;
        else return Reject("Local direction is not established by EMA alignment and recent progress.");

        if (vwap > 0m && (direction == Direction.Buy ? bars[^1].Close <= vwap : bars[^1].Close >= vwap))
            return Reject("The resumption close is on the wrong side of VWAP.");

        var latest = bars[^1];
        var prior = bars[^2];
        var recent = bars.TakeLast(4).SkipLast(1).ToArray();
        var pullbackSeen = direction == Direction.Buy
            ? recent.Any(bar => bar.Close < bar.Open || bar.Low <= fast + atr * .15m)
            : recent.Any(bar => bar.Close > bar.Open || bar.High >= fast - atr * .15m);
        var resumed = direction == Direction.Buy
            ? latest.Close > latest.Open && latest.Close > prior.High
            : latest.Close < latest.Open && latest.Close < prior.Low;
        if (!pullbackSeen || !resumed)
            return Reject("Waiting for the first directional close through the prior candle after a pullback.");

        var extensionAnchor = anchorExtensionBeforeTrigger
            ? TechnicalIndicators.ExponentialMovingAverage(closes[..^1], Math.Min(3, closes.Length-1)) : fast;
        var extension = Math.Abs(latest.Close - extensionAnchor) / atr;
        if (extension > MaximumExtensionAtr)
            return Reject($"Resumption is {extension:F2} ATR from the fast EMA; entry would chase the move.");

        var swing = direction == Direction.Buy
            ? bars.TakeLast(4).Min(bar => bar.Low)
            : bars.TakeLast(4).Max(bar => bar.High);
        var stop = direction == Direction.Buy ? swing - .10m * atr : swing + .10m * atr;
        if (stop <= 0m || (direction == Direction.Buy ? stop >= latest.Close : stop <= latest.Close))
            return Reject("The completed pullback does not define positive structural risk.");
        var risk = Math.Abs(latest.Close - stop);
        var confidence = Math.Clamp(.55m + Math.Abs(net) / atr * .04m, .55m, .72m);
        return new(direction, confidence, stop,
            direction == Direction.Buy ? latest.Close + 1.8m * risk : latest.Close - 1.8m * risk,
            ["Local EMA direction and recent price progress agree.",
             "A completed pullback was followed by the first close through the prior candle.",
             $"Entry extension is {extension:F2} ATR; the current option risk and exit controls remain authoritative."]);
    }

    public static StrategySignal ToSignal(StrategyEvaluationContext context,
        EarlyContinuationDecision decision)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Direction is not { } direction)
            throw new ArgumentException("An eligible continuation decision is required.", nameof(decision));
        return new(Guid.NewGuid(), Strategy, Version, context.InstrumentId,
            direction, SignalEntryType.Market, context.CurrentPrice, decision.Stop,
            decision.Target, 1.8m, decision.Confidence, context.Regime,
            decision.Reasons, ["The completed pullback low/high is invalidated."],
            context.ObservedAtUtc.ToUniversalTime(),
            context.ObservedAtUtc.AddSeconds(Math.Max(60, context.CandleIntervalSeconds * 2))
                .ToUniversalTime());
    }

    private static EarlyContinuationDecision Reject(string reason) => new(null, 0m, 0m, 0m, [reason]);

    private static decimal Atr(StrategyPriceBar[] bars) => bars.Skip(1)
        .Select((bar, index) => Math.Max(bar.High - bar.Low,
            Math.Max(Math.Abs(bar.High - bars[index].Close), Math.Abs(bar.Low - bars[index].Close))))
        .DefaultIfEmpty(0m).Average();
}
