using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Strategies;

internal sealed record NiftyRangeEntry(Direction Side, decimal Level, decimal Boundary,
    StrategyPriceBar Anchor, string Reason)
{
    public static bool Exhausted(StrategyEvaluationContext context, Direction side)
    {
        var structure = MarketStructureQualityAnalyzer.Analyze(context.RecentCandles, side,
            context.CurrentPrice, context.Vwap, context.AtrPercent, context.OpeningRangeHigh, context.OpeningRangeLow);
        return structure.State != MarketStructureQualityState.Unavailable &&
            EntryConfidenceReview.EntryTiming(structure.MoveMaturityAtr) is { Points: 0 };
    }

    public static NiftyRangeEntry? Find(StrategyEvaluationContext context)
    {
        var bars = context.RecentCandles;
        var interval = context.CandleIntervalSeconds;
        if (interval is not (60 or 300) || bars.Count < 8 ||
            bars[^1].OpenTimeUtc.AddSeconds(interval) != context.ObservedAtUtc ||
            bars[^1].Close != context.CurrentPrice) return null;
        var last = bars[^1];
        if (last.Close == last.Open) return null;
        var buy = last.Close > last.Open;
        var side = buy ? Direction.Buy : Direction.Sell;
        var sign = buy ? 1m : -1m;
        decimal Edge(StrategyPriceBar b) => buy ? b.High : -b.Low;
        decimal Back(StrategyPriceBar b) => buy ? b.Low : -b.High;

        // Freeze the six-bar level and volatility BEFORE the break. A rolling
        // low/high in a one-way move is not a new level on every candle.
        for (int age = 0; age <= 2; age++)
        {
            int index = bars.Count - 1 - age;
            if (index < 6) break;
            var window = bars.Take(index).TakeLast(15).ToArray();
            var first = index - window.Length;
            if (Enumerable.Range(first + 1, bars.Count - first - 1)
                .Any(i => bars[i].OpenTimeUtc - bars[i-1].OpenTimeUtc != TimeSpan.FromSeconds(interval))) break;
            var range = window.TakeLast(6).ToArray();
            var level = range.Max(Edge);
            var atr = EntryOpportunityPolicy.Atr(window);
            var tolerance = .25m * atr;
            var limit = level + FirstEntryTimingPolicy.MaximumTriggerExtensionAtr * atr;
            var breakout = bars[index];
            if (atr <= 0m || sign * breakout.Close <= level || sign * last.Close <= level ||
                sign * last.Close > limit || sign * breakout.Close <= sign * breakout.Open) continue;

            // A one-sided move can print a succession of new lows/highs and
            // tiny wicks. At zero timing, require a real shelf even on a return.
            if (age == 0 || Exhausted(context, side))
            {
                var tests = Enumerable.Range(0, range.Length).Where(i => Edge(range[i]) >= level - tolerance).ToArray();
                if (tests.Length < 2 ||
                    !range[(tests[0]+1)..tests[^1]].Any(b => sign * b.Close < level - tolerance)) continue;
            }
            if (age == 0)
            {
                if (bars.Count < 15 || sign * last.Open > level || Exhausted(context, side)) continue;
                return new(side, sign * level, sign * limit, last,
                    "First close through a repeatedly tested six-candle level within its original price budget.");
            }

            var test = bars[index + 1];
            if (Math.Abs(Back(test) - level) > tolerance || Back(test) >= sign * breakout.Close ||
                Back(test) >= sign * test.Open || sign * test.Close <= level) continue;
            // A rejection can confirm at its own close. A weak retest must
            // wait for a separate clearance, still inside the original limit.
            var rejected = sign * test.Close > sign * test.Open &&
                sign * test.Close > (Edge(test) + Back(test)) / 2m;
            if (age == 1 ? !rejected : rejected || sign * last.Close <= Edge(test)) continue;
            return new(side, sign * level, sign * limit, test, age == 1
                ? "First rejection at the previously broken six-candle level."
                : "Fresh clearance of an indecisive retest of the original six-candle level.");
        }
        return null;
    }
}
