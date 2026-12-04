using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record FirstEntryTimingDecision(bool Permitted, decimal AtrExtension,
    decimal ImpulseBodyAtr, IReadOnlyList<string> Reasons);

public static class FirstEntryTimingPolicy
{
    // Shared by Nifty production (paper/live) and historical signal replay.
    public const string Version = "nifty-entry-timing-v3-unreset-impulse";
    public const decimal MaximumTriggerExtensionAtr = .65m;
    public const decimal MaximumImpulseBodyAtr = 1.30m;

    public static bool HasUnresetImpulse(IReadOnlyList<StrategyPriceBar> source, Direction direction)
    {
        if (source.Count < 17) return false;
        var bars = source.TakeLast(30).ToArray();
        var sign = direction == Direction.Buy ? 1m : -1m;
        for (var i = bars.Length - 3; i < bars.Length - 1; i++)
        {
            var atr = Atr(bars.Take(i + 1).TakeLast(15).ToArray());
            if (atr <= 0m || sign * (bars[i].Close - bars[i].Open) <= MaximumImpulseBodyAtr * atr)
                continue;
            var after = bars.Skip(i + 1).ToArray();
            var cadence = bars[i].OpenTimeUtc - bars[i - 1].OpenTimeUtc;
            if (cadence.TotalSeconds is not (60 or 300) ||
                bars.Skip(i).Zip(after).Any(p => p.Second.OpenTimeUtc - p.First.OpenTimeUtc != cadence)) continue;
            if (after.All(b => sign * (b.Close - b.Open) > 0m && sign * (b.Close - bars[i].Close) > 0m))
                return true;
        }
        return false;
    }

    public static FirstEntryTimingDecision Evaluate(IReadOnlyList<StrategyPriceBar> source,
        Direction direction)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Count < 15) return new(false, 0, 0, ["At least 15 completed candles are required for entry timing."]);
        var bars = source.TakeLast(Math.Min(30, source.Count)).ToArray();
        var atr = Atr(bars.TakeLast(15).ToArray());
        if (atr <= 0) return new(false, 0, 0, ["ATR is unavailable for entry timing."]);
        var latest = bars[^1];
        var prior = bars.SkipLast(1).TakeLast(8).ToArray();
        var trigger = direction == Direction.Buy ? prior.Max(x => x.High) : prior.Min(x => x.Low);
        var extension = (direction == Direction.Buy ? latest.Close - trigger : trigger - latest.Close) / atr;
        var impulse = Math.Abs(latest.Close - latest.Open) / atr;
        var reasons = new List<string>();
        if (extension > MaximumTriggerExtensionAtr) reasons.Add($"Entry is {extension:F2} ATR beyond its eight-bar trigger (limit {MaximumTriggerExtensionAtr:F2}); the move is already extended.");
        if (impulse > MaximumImpulseBodyAtr) reasons.Add($"The latest candle body is {impulse:F2} ATR (limit {MaximumImpulseBodyAtr:F2}); entering after this impulse risks buying the exhaustion.");
        return new(reasons.Count == 0, extension, impulse,
            reasons.Count == 0 ? ["Entry remains inside the first-entry timing budget."] : reasons);
    }

    private static decimal Atr(StrategyPriceBar[] bars)
    {
        var ranges = new List<decimal>();
        for (var i = 1; i < bars.Length; i++)
            ranges.Add(Math.Max(bars[i].High - bars[i].Low,
                Math.Max(Math.Abs(bars[i].High - bars[i - 1].Close), Math.Abs(bars[i].Low - bars[i - 1].Close))));
        return ranges.Count == 0 ? 0 : ranges.Average();
    }
}
