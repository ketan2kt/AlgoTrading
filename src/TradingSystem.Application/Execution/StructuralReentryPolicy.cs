using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record StructuralReentryDecision(bool Permitted, bool NewStructureObserved,
    int CompletedBarsSinceExit, IReadOnlyList<string> Reasons);

public static class StructuralReentryPolicy
{
    public static StructuralReentryDecision Evaluate(IReadOnlyList<StrategyPriceBar> source,
        Direction direction, DateTimeOffset? previousExitUtc,
        bool persistentDirectionalContext = false, bool relaxedNiftyEntries = false)
        => EvaluateCore(source, direction, previousExitUtc, persistentDirectionalContext, relaxedNiftyEntries, null, 0);

    public static StructuralReentryDecision EvaluateSensex(IReadOnlyList<StrategyPriceBar> source,
        Direction direction, DateTimeOffset? previousExitUtc, bool persistentDirectionalContext,
        DateTimeOffset? priorProfitableThesisEntry, int intervalSeconds)
        => EvaluateCore(source, direction, previousExitUtc, persistentDirectionalContext, false,
            priorProfitableThesisEntry, intervalSeconds);

    private static StructuralReentryDecision EvaluateCore(IReadOnlyList<StrategyPriceBar> source,
        Direction direction, DateTimeOffset? previousExitUtc, bool persistentDirectionalContext,
        bool relaxedNiftyEntries, DateTimeOffset? priorProfitableThesisEntry, int intervalSeconds)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (previousExitUtc is null)
            return new(true, true, 0, ["No prior same-direction exit exists in this session."]);

        var afterExit = source.Where(x => x.OpenTimeUtc > previousExitUtc.Value).ToArray();
        // First entries remain untouched. After a persistent trend entry exits, require
        // a full pullback/base plus a separate completed trigger candle before re-entry.
        var minimumBars = (persistentDirectionalContext ? 4 : 5) - (relaxedNiftyEntries ? 1 : 0);
        if (afterExit.Length < minimumBars)
            return new(false, false, afterExit.Length,
                [$"Only {afterExit.Length} completed candle(s) exist after the previous same-direction exit; a fresh structure has not formed."]);

        var closes = source.Select(x => x.Close).ToArray();
        var fast = TechnicalIndicators.ExponentialMovingAverage(closes, Math.Min(9, closes.Length));
        var atr = Atr(source.TakeLast(Math.Min(15, source.Count)).ToArray());
        var latest = afterExit[^1];
        var prior = afterExit[^2];
        var meaningfulRange = atr > 0 && afterExit.Max(x => x.High) - afterExit.Min(x => x.Low) >=
            atr * (relaxedNiftyEntries ? .50m : .75m);
        var resetDepth = atr * (relaxedNiftyEntries ? .05m : .15m);
        var reset = direction == Direction.Buy
            ? afterExit.SkipLast(1).Any(x => x.Low <= fast - resetDepth) && meaningfulRange && latest.Close > fast &&
              latest.Close > latest.Open && latest.Close > prior.Close
            : afterExit.SkipLast(1).Any(x => x.High >= fast + resetDepth) && meaningfulRange && latest.Close < fast &&
              latest.Close < latest.Open && latest.Close < prior.Close;
        var continuationBase = false;
        if (persistentDirectionalContext && afterExit.Length >= 4 && atr > 0m)
        {
            var baseBars = afterExit.TakeLast(4).ToArray();
            var baseRange = baseBars.SkipLast(1).Max(x => x.High) -
                            baseBars.SkipLast(1).Min(x => x.Low);
            var pauseObserved = baseBars.SkipLast(1).Any(x => direction == Direction.Buy
                ? x.Close <= x.Open : x.Close >= x.Open);
            continuationBase = pauseObserved && baseRange <= atr * (relaxedNiftyEntries ? 1.35m : 1.10m) && meaningfulRange &&
                (direction == Direction.Buy
                    ? latest.Close > baseBars.SkipLast(1).Max(x => x.High) &&
                      latest.Close > latest.Open && latest.Close > fast
                    : latest.Close < baseBars.SkipLast(1).Min(x => x.Low) &&
                      latest.Close < latest.Open && latest.Close < fast);
        }
        if (reset && !continuationBase && priorProfitableThesisEntry is { } entry &&
            !ConfirmedReset(source, direction, entry, previousExitUtc.Value, intervalSeconds))
            return new(false, false, afterExit.Length,
                ["No pullback touched its own EMA after the profitable trade, and two closes have not cleared that trade's extreme."]);
        return reset || continuationBase
            ? new(true, true, afterExit.Length,
                [continuationBase
                    ? "A compact continuation base and direction-aligned break formed after the previous exit."
                    : "A completed pullback and rejection formed after the previous same-direction exit."])
            : new(false, false, afterExit.Length,
                ["Time alone is insufficient: no completed EMA pullback-and-rejection reset exists after the previous same-direction exit."]);
    }

    // An older low/high cannot touch a moving average first reached on a later bar.
    // Independently accepted progress past the preceding position also proves a new leg.
    private static bool ConfirmedReset(IReadOnlyList<StrategyPriceBar> bars, Direction direction,
        DateTimeOffset opened, DateTimeOffset exited, int seconds)
    {
        if (seconds <= 0 || opened > exited || bars.Count < 2) return false;
        decimal ema = 0m;
        for (var i = 0; i < bars.Count - 1; i++)
        {
            var b = bars[i];
            ema += (b.Close - ema) * (i < 9 ? 1m / (i + 1) : .2m);
            if (b.OpenTimeUtc <= exited || i < 8) continue;
            var end = i + 1;
            var depth = .15m * Atr(bars.Skip(Math.Max(0, end - 15)).Take(Math.Min(end, 15)).ToArray());
            if (depth > 0 && (direction == Direction.Buy ? b.Low <= ema - depth : b.High >= ema + depth))
                return true;
        }
        if (bars[0].OpenTimeUtc > opened || bars[^2].OpenTimeUtc <= exited) return false;
        var interval = TimeSpan.FromSeconds(seconds);
        var window = bars.Where(b => b.OpenTimeUtc + interval > opened && b.OpenTimeUtc <= exited).ToArray();
        if (window.Length == 0 || window[0].OpenTimeUtc > opened || window[^1].OpenTimeUtc + interval < exited ||
            window.Zip(window.Skip(1)).Any(p => p.Second.OpenTimeUtc - p.First.OpenTimeUtc != interval) ||
            bars[^1].OpenTimeUtc - bars[^2].OpenTimeUtc != interval) return false;
        var level = direction == Direction.Buy ? window.Max(b => b.High) : window.Min(b => b.Low);
        return direction == Direction.Buy ? Math.Min(bars[^2].Close, bars[^1].Close) > level
            : Math.Max(bars[^2].Close, bars[^1].Close) < level;
    }

    private static decimal Atr(StrategyPriceBar[] bars)
    {
        if (bars.Length < 2) return 0;
        var ranges = new List<decimal>();
        for (var i = 1; i < bars.Length; i++)
            ranges.Add(Math.Max(bars[i].High - bars[i].Low,
                Math.Max(Math.Abs(bars[i].High - bars[i - 1].Close), Math.Abs(bars[i].Low - bars[i - 1].Close))));
        return ranges.Average();
    }
}
