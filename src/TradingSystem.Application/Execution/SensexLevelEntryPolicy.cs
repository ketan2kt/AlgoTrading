using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// These are independent sources of regular Sensex entries. Neither consumes
// a breakout signal. All levels are fixed before the trade's confirming bar.
public static class SensexLevelEntryPolicy
{
    public const string Version = "sensex-level-entries-v2/" + EntryOpportunityPolicy.Version;
    public const string Scan = "Sensex level test";
    public const string Reversal = "Sensex failed breakout reversal";
    public const string Pullback = "Sensex trend zone retest";
    private const int Window = 15;

    // The level patterns use index OHLC. Only the regime and structure checks
    // need a reference price. Never turn a quiet future into participation.
    public sealed record LevelContext(decimal Reference, MarketStateAssessmentV2 State,
        decimal Vwap, decimal RelativeVolume);

    public static LevelContext Context(
        IReadOnlyList<StrategyPriceBar> bars, SensexFutureConfirmation futures, decimal fast, decimal slow)
    {
        // Cash can arrive first. Do not credit an active previous minute to
        // a new candle whose actual futures volume is not yet known.
        if (bars.Count > 0 && futures.Ready && futures.LatestFutureAtUtc == bars[^1].OpenTimeUtc)
            return new(futures.Vwap, MarketStateRouterV2.Analyze(bars, futures.Vwap, fast, slow),
                futures.Vwap, futures.RelativeVolume);

        var reason = futures.Ready ? "AwaitingSameMinute" : futures.Status;
        var reference = bars.Count == 0 ? 0m : EarlyPeerEntryPolicy.IndexReference(bars);
        var state = MarketStateRouterV2.Analyze(bars, reference, fast, slow, "Index mean");
        return new(reference, state with
        {
            Evidence = [.. state.Evidence, FormattableString.Invariant(
                $"Sensex price-only context: {reason}; {Math.Min(40, bars.Count)}-bar index mean {reference:F2}. No futures volume credit.")]
        }, 0m, 0m);
    }

    internal sealed record Setup(Direction Side, string Name, decimal Level, decimal Boundary,
        decimal Limit, DateTimeOffset Origin, string Reason);

    public static SensexEntrySelection Select(IReadOnlyList<StrategyPriceBar> completed,
        int interval, bool hasActivePosition, decimal contextConfidence,
        Func<SensexEntrySelection, EntryOpportunityReadiness> readiness)
    {
        ArgumentNullException.ThrowIfNull(completed);
        ArgumentNullException.ThrowIfNull(readiness);
        if (hasActivePosition) return Wait("An existing position owns this market.");
        if (interval is not (60 or 300) || completed.Count < Window)
            return Wait("Waiting for completed Sensex bars.");
        var bars = completed.TakeLast(Window).ToArray();
        var cadence = TimeSpan.FromSeconds(interval);
        if (bars.Zip(bars.Skip(1)).Any(p => p.Second.OpenTimeUtc - p.First.OpenTimeUtc != cadence) ||
            bars.Any(b => b.Low <= 0m || b.Low > Math.Min(b.Open, b.Close) || b.High < Math.Max(b.Open, b.Close)))
            return Wait("Incomplete or invalid Sensex level history.");
        var atr = EntryOpportunityPolicy.Atr(bars[..^1]);
        if (atr <= 0m) return Wait("No usable price range before the trigger.");

        var setups = Patterns(bars, atr).ToList();
        if (setups.Count == 0)
            return Wait("No failed break with a rejected retest or first held trend-zone pullback.");
        if (setups.Any(s => s.Side != setups[0].Side))
            return Wait("Conflicting levels on the same completed candle.");

        // A single bar can touch two reference levels. Prefer the nearer one,
        // never submit two trades, and never fall back to a momentum route.
        var price = bars[^1].Close;
        var routes = setups.OrderBy(s => Math.Abs(price - s.Level)).Select(s =>
        {
            var evidence = FormattableString.Invariant(
                $"{s.Reason} Level {s.Level:F2}, origin {s.Origin:O}, confirmation {price:F2}, entry limit {s.Limit:F2}.");
            var entry = new SensexEntrySelection(new(s.Side, contextConfidence, s.Name, [evidence]),
                true, false, null, null);
            return new EntryOpportunityRoute<SensexEntrySelection>(entry, s.Side, s.Name,
                EntryOpportunityPolicy.Playbook(s.Name), s.Boundary,
                MarketOptionPositionPolicy.ExitPlan("sensex", s.Name),
                MarketOptionPositionPolicy.AllowsTargetExtension(s.Name))
            {
                AcceptanceLevel = s.Level,
                MinimumEntry = Math.Min(s.Boundary, s.Limit),
                MaximumEntry = Math.Max(s.Boundary, s.Limit)
            };
        });
        var choice = EntryOpportunityPolicy.Select("sensex", completed, interval, routes, readiness);
        return choice.Candidate is { } selected
            ? selected with { Opportunity = choice.Opportunity, Candidate = selected.Candidate with
                { Reasons = [.. selected.Candidate.Reasons, .. choice.Reasons] } }
            : new(new(null, 0m, Scan, choice.Reasons), false, false, null, null);
    }

    internal static IEnumerable<Setup> Patterns(StrategyPriceBar[] bars, decimal atr)
    {
        foreach (var side in new[] { Direction.Buy, Direction.Sell })
        {
            if (FailedBreak(bars, side, atr) is { } reversal) yield return reversal;
            if (HeldPullback(bars, side, atr) is { } pullback) yield return pullback;
        }
    }

    private static SensexEntrySelection Wait(string reason) =>
        new(new(null, 0m, Scan, [reason]), false, false, null, null);

    // All comparisons are expressed in the trade direction. For calls the
    // failed break is below support; for puts it is above resistance.
    private static Setup? FailedBreak(StrategyPriceBar[] bars, Direction side, decimal atr)
    {
        var sign = side == Direction.Buy ? 1m : -1m;
        decimal Edge(StrategyPriceBar bar) => side == Direction.Buy ? bar.Low : bar.High;
        var test = bars[^1];
        var reclaim = bars[^2];
        if (sign * (test.Close - test.Open) <= 0m || sign * (test.Close - reclaim.Close) <= 0m ||
            sign * (reclaim.Close - reclaim.Open) <= 0m) return null;
        var basis = bars[..^3];
        var edge = basis.Min(b => sign * Edge(b));
        // Two independent touches, separated by an actual move away. The
        // sweep and the reclaim may not establish the level themselves.
        var first = Array.FindIndex(basis, b => sign * Edge(b) <= edge + .20m * atr);
        var last = Array.FindLastIndex(basis, b => sign * Edge(b) <= edge + .20m * atr);
        if (last - first < 2 || !basis[(first + 1)..last].Any(b => sign * b.Close >= edge + .50m * atr))
            return null;

        var sweep = bars[^3];
        var reach = FirstEntryTimingPolicy.MaximumTriggerExtensionAtr * atr;
        if (sign * Edge(sweep) > edge - .10m * atr || sign * sweep.Close >= edge ||
            sign * reclaim.Close <= edge || sign * Edge(test) > edge + .20m * atr ||
            sign * Edge(test) < edge - .20m * atr || sign * test.Close > edge + reach)
            return null;
        var level = sign * edge;
        return new(side, Reversal, level, level, level + sign * reach, sweep.OpenTimeUtc,
            "Break of a previously tested level failed; the reclaim held on a separate retest.");
    }

    private static Setup? HeldPullback(StrategyPriceBar[] bars, Direction side, decimal atr)
    {
        var sign = side == Direction.Buy ? 1m : -1m;
        decimal Top(StrategyPriceBar b) => side == Direction.Buy ? b.High : -b.Low;
        decimal Bottom(StrategyPriceBar b) => side == Direction.Buy ? b.Low : -b.High;
        var test = bars[^1];
        var against = bars[^2];
        var close = sign * test.Close;
        // First response through the opposing candle's body, not a breakout
        // above the entire retracement. Reject a gap straight over the zone.
        if (sign * (against.Close - against.Open) >= 0m || sign * (test.Close - test.Open) <= 0m ||
            close <= sign * (against.Open + against.Close) / 2m)
            return null;

        var reach = FirstEntryTimingPolicy.MaximumTriggerExtensionAtr * atr;
        // A prior resistance becoming support, or a confirmed higher swing
        // low holding in an uptrend (mirror both for a downtrend).
        for (var i = bars.Length - 3; i >= 8; i--)
        {
            var earlier = bars[(i - 8)..(i - 4)];
            var later = bars[(i - 4)..i];
            if (later.Max(Top) <= earlier.Max(Top) || later.Min(Bottom) <= earlier.Min(Bottom))
                continue;
            var impulse = bars[i];
            var priorEdge = later.Max(Top);
            var pushed = sign * impulse.Close >= priorEdge + .10m * atr && sign * (impulse.Close - impulse.Open) > 0m;
            var pivot = Bottom(impulse);
            var higherLow = i <= bars.Length - 5 && pivot > earlier.Min(Bottom) &&
                pivot < Bottom(bars[i - 1]) && pivot < Bottom(bars[i - 2]) &&
                pivot < Bottom(bars[i + 1]) && pivot < Bottom(bars[i + 2]) &&
                bars[(i + 1)..^2].Max(Top) > priorEdge;
            if (!pushed && !higherLow) continue;
            var level = pushed ? priorEdge : pivot;
            if (close <= level || close > level + reach || sign * against.Close <= level ||
                Bottom(test) < level - .25m * atr || Bottom(against) < level - .25m * atr ||
                Math.Min(Bottom(test), Bottom(against)) > level + .25m * atr) continue;

            var before = bars[i..^2];
            if (before.Max(Top) - sign * against.Close < .50m * atr || close >= before.Max(Top))
                continue;
            // First test only. A previously broken or already defended level
            // cannot be used again without fresh structure.
            if (bars[(i + 1)..^2].Any(b => Bottom(b) <= level + .25m * atr)) continue;
            return new(side, Pullback, sign * level, sign * level, sign * (level + reach),
                impulse.OpenTimeUtc, pushed ? "First response at a held breakout level in trend." :
                    "First response at a defended swing in trend.");
        }
        return null;
    }
}
