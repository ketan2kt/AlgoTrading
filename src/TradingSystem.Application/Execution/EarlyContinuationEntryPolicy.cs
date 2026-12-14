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
    public const string Version = "early-pullback-resumption-v2-causal-pullback";
    // This tag is scoped to Strategy. The descriptive policy version above is
    // also used in composite research identifiers, not in the two varchar(40) columns.
    internal const string SignalVersion = "v2-causal-pullback";
    public const string NiftyVersion = Version + "/nifty-pre-trigger-extension";
    public const string BodyReclaimVersion = "completed-pullback-body-reclaim-v1";
    public const string HeldBaseVersion = "completed-held-base-reclaim-v1";
    public const int MinimumBars = 5;
    public const decimal MaximumExtensionAtr = 1.25m;

    public static EarlyContinuationDecision EvaluateNifty(IReadOnlyList<StrategyPriceBar> source,
        decimal vwap = 0m) => Evaluate(source, vwap, anchorExtensionBeforeTrigger: true);

    // A two/three-candle pullback need not wait for the next five-minute bucket
    // if it holds the established swing and its entire body base is reclaimed.
    // This is a distinct completed pattern, not a relaxed breakout threshold.
    public static EarlyContinuationDecision EvaluateHeldBaseReclaim(IReadOnlyList<StrategyPriceBar> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Count < 15) return Reject("Waiting for a completed held pullback base.");
        var tail = source.TakeLast(16).ToArray();
        var cadence = tail[^1].OpenTimeUtc-tail[^2].OpenTimeUtc;
        if (cadence.TotalSeconds is not (60 or 300) ||
            tail.Zip(tail.Skip(1)).Any(p=>p.Second.OpenTimeUtc-p.First.OpenTimeUtc!=cadence) ||
            tail.Any(b=>b.Close<=0m || b.High<Math.Max(b.Open,b.Close) || b.Low>Math.Min(b.Open,b.Close)))
            return Reject("The held pullback needs continuous valid completed bars.");
        var latest=source[^1];
        var prefix=source.SkipLast(1).TakeLast(12).ToArray();
        var fast=TechnicalIndicators.ExponentialMovingAverage(prefix.Select(b=>b.Close).ToArray(),3);
        var previousAtr=Atr(prefix);var currentAtr=Atr(source.TakeLast(12).ToArray());
        if(previousAtr<=0m || currentAtr<=0m || Math.Abs(latest.Close-fast)>MaximumExtensionAtr*currentAtr)
            return Reject("The held-base reclaim exceeds the pre-trigger entry budget.");
        foreach(var length in new[]{2,3})
        {
            var preceding=source.Take(source.Count-length-1).ToArray();
            var before=preceding.TakeLast(12).ToArray();
            if(before.Length<5)continue;
            var closes=before.Select(b=>b.Close).ToArray();var atr=Atr(before);
            if(atr<=0m)continue;
            var preFast=TechnicalIndicators.ExponentialMovingAverage(closes,3);
            var preSlow=TechnicalIndicators.ExponentialMovingAverage(closes,5);
            var progress=closes[^1]-closes[^4];
            Direction? direction=preFast>preSlow && progress>=.30m*atr ? Direction.Buy :
                preFast<preSlow && progress<=-.30m*atr ? Direction.Sell : null;
            if(direction is null)continue;
            var sign=direction==Direction.Buy ? 1m:-1m;
            // The held base must escape the completed five-minute range. Its
            // candle colour is not a veto when the completed trigger itself
            // establishes progress beyond that range in the retained direction.
            var five=MiddayChopConfirmationPolicy.AggregateFiveMinuteBars(preceding,(int)cadence.TotalSeconds).TakeLast(2).ToArray();
            if(five.Length!=2 || five[1].OpenTimeUtc-five[0].OpenTimeUtc!=TimeSpan.FromMinutes(5) ||
                sign*(latest.Close-five[0].Close)<=0m)continue;
            // Reclaiming a small pause inside the supporting five-minute candle
            // is not yet continuation. The completed trigger must clear that
            // candle's directional extreme, without waiting for another bucket.
            var continuationLevel=direction==Direction.Buy ? five[1].High:five[1].Low;
            if(sign*(latest.Close-continuationLevel)<=0m)continue;
            var acceptedBoundary=direction==Direction.Buy ? five[1].Low:five[1].High;
            if(source.Skip(preceding.Length).Any(b=>sign*(b.Close-acceptedBoundary)<0m))continue;
            var pause=source.Skip(source.Count-length-1).Take(length).ToArray();
            var swing=direction==Direction.Buy ? before.TakeLast(4).Min(b=>b.Low) : before.TakeLast(4).Max(b=>b.High);
            var held=direction==Direction.Buy ? pause.All(b=>b.Low>swing) && latest.Low>=pause[^1].Low :
                pause.All(b=>b.High<swing) && latest.High<=pause[^1].High;
            var body=direction==Direction.Buy ? pause.Max(b=>Math.Max(b.Open,b.Close)) : pause.Min(b=>Math.Min(b.Open,b.Close));
            if(!held || !pause.Any(b=>sign*(b.Close-b.Open)<0m) ||
                sign*(pause[^1].Close-pause[0].Open)>=0m || sign*(latest.Close-latest.Open)<=0m ||
                sign*(latest.Close-body)<=0m)continue;
            var stop=direction==Direction.Buy ? pause.Min(b=>b.Low)-.10m*previousAtr : pause.Max(b=>b.High)+.10m*previousAtr;
            var risk=sign*(latest.Close-stop);
            if(stop<=0m || risk<=0m)continue;
            return new(direction,.55m,stop,latest.Close+sign*1.8m*risk,
                ["Direction preceded the multi-candle pullback; the protected swing remained intact.",
                 "A completed candle reclaimed the entire held body base inside the pre-trigger extension budget."]);
        }
        return Reject("No completed held-base reclaim is ready.");
    }

    // A counter-colour pullback can have an upper/lower rejection wick. The
    // first close reclaiming its BODY can establish resumption before a later
    // close clears that wick. Require direction to exist BEFORE the pullback,
    // its structural extreme to hold, and the original pre-trigger entry budget.
    public static EarlyContinuationDecision EvaluateBodyReclaim(IReadOnlyList<StrategyPriceBar> source,
        decimal vwap = 0m) => EvaluateReclaim(source, vwap, null);

    // A pressure turn may advance the trigger to a completed reclaim of both
    // midpoints. Trend, held extreme, EMA, VWAP and risk calculations stay shared.
    internal static EarlyContinuationDecision EvaluateReclaim(IReadOnlyList<StrategyPriceBar> source,
        decimal vwap, Direction? pressureTurn)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Count < 12) return Reject("Waiting for an established completed pullback base.");
        var bars = source.TakeLast(12).ToArray();
        var cadence = bars[1].OpenTimeUtc - bars[0].OpenTimeUtc;
        var history = source.TakeLast(14).ToArray();
        if (cadence.TotalSeconds is not (60 or 300) ||
            history.Any(b => b.Close <= 0m || b.High < Math.Max(b.Open,b.Close) || b.Low > Math.Min(b.Open,b.Close)) ||
            history.Zip(history.Skip(1)).Any(p => p.Second.OpenTimeUtc-p.First.OpenTimeUtc != cadence))
            return Reject("A continuous valid completed-candle base is required.");
        var beforePullback = source.Take(source.Count-2).TakeLast(12).ToArray();
        var closes = beforePullback.Select(b=>b.Close).ToArray();
        var fast = TechnicalIndicators.ExponentialMovingAverage(closes,3);
        var slow = TechnicalIndicators.ExponentialMovingAverage(closes,5);
        var atr = Atr(beforePullback);
        if (atr <= 0m) return Reject("ATR is unavailable before the pullback.");
        var progress = closes[^1]-closes[^4];
        Direction? direction = fast>slow && progress>=.30m*atr ? Direction.Buy
            : fast<slow && progress<=-.30m*atr ? Direction.Sell : null;
        if (direction is null) return Reject("Direction was not established before the pullback.");
        var sign = direction==Direction.Buy ? 1m : -1m;
        var previous = bars[^2]; var latest = bars[^1];
        var previousPrefix = source.Take(source.Count-1).TakeLast(12).ToArray();
        var previousEma = TechnicalIndicators.ExponentialMovingAverage(previousPrefix.Select(b=>b.Close).ToArray(),3);
        var previousAtr = Atr(previousPrefix);
        var swing = direction==Direction.Buy ? beforePullback.TakeLast(4).Min(b=>b.Low)
            : beforePullback.TakeLast(4).Max(b=>b.High);
        var touched = direction==Direction.Buy ? previous.Low<=previousEma+.15m*previousAtr
            : previous.High>=previousEma-.15m*previousAtr;
        var held = direction==Direction.Buy ? previous.Low> swing && latest.Low>=previous.Low
            : previous.High<swing && latest.High<=previous.High;
        var trigger = pressureTurn == null ? previous.Open : (previous.Open + previous.Close) / 2m;
        if (pressureTurn != null && pressureTurn != direction ||
            sign*(previous.Close-previous.Open)>=0m || sign*(latest.Close-latest.Open)<=0m ||
            sign*(latest.Close-trigger)<=0m || !touched || !held)
            return Reject("Waiting for a held pullback and a completed close reclaiming its body.");
        var currentAtr = Atr(bars);
        if (currentAtr<=0m) return Reject("ATR is unavailable for the reclaimed pullback.");
        var extension = Math.Abs(latest.Close-previousEma)/currentAtr;
        if (extension>MaximumExtensionAtr ||
            vwap>0m && sign*(latest.Close-vwap)<=0m)
            return Reject("The reclaimed pullback is outside its existing extension/VWAP budget.");
        var stop = direction==Direction.Buy ? previous.Low-.10m*previousAtr : previous.High+.10m*previousAtr;
        var risk = sign*(latest.Close-stop);
        if (stop<=0m || risk<=0m) return Reject("The held pullback does not define positive structural risk.");
        return new(direction,.55m,stop,latest.Close+sign*1.8m*risk,
            ["Direction was established before the counter-colour pullback.",
             pressureTurn == null ? "The pullback extreme held and its body was reclaimed on a completed candle." :
                "The pullback held and its body midpoint was reclaimed with a futures pressure turn.",
             "Entry uses the pre-trigger extension budget; option stops, sizing and protection remain unchanged."]);
    }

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
        // A trigger cannot manufacture a past pullback by lifting/lowering the
        // EMA against which earlier candles are classified. Each completed
        // pullback candle owns its contemporaneous EMA; the trigger is excluded.
        var recent = Enumerable.Range(Math.Max(0, bars.Length - 4), Math.Min(3, bars.Length - 1));
        var pullbackSeen = direction == Direction.Buy
            ? recent.Any(index => bars[index].Close < bars[index].Open || TouchedPullback(index, true))
            : recent.Any(index => bars[index].Close > bars[index].Open || TouchedPullback(index, false));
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

        bool TouchedPullback(int index, bool bullish)
        {
            // Reconstruct this candle's own completed prefix, including the
            // older context its original 12-bar EMA/ATR calculation had.
            var prefix = source.Take(source.Count - bars.Length + index + 1).TakeLast(12).ToArray();
            var ema = TechnicalIndicators.ExponentialMovingAverage(prefix.Select(bar => bar.Close).ToArray(),
                Math.Min(3, prefix.Length));
            var tolerance = Atr(prefix) * .15m;
            return bullish ? bars[index].Low <= ema + tolerance : bars[index].High >= ema - tolerance;
        }
    }

    public static StrategySignal ToSignal(StrategyEvaluationContext context,
        EarlyContinuationDecision decision)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Direction is not { } direction)
            throw new ArgumentException("An eligible continuation decision is required.", nameof(decision));
        return new(Guid.NewGuid(), Strategy, SignalVersion, context.InstrumentId,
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
