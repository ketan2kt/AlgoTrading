using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// A failed rebound in a falling session is a reversal of the local rally,
// not a continuation of the preceding sell-off.
public static class NiftyFailedReboundPolicy
{
    public const string Id = "nifty-failed-rebound-reversal";
    public const string Version = "1";

    public static StrategySignal? Find(StrategyEvaluationContext context, IReadOnlyList<StrategyPriceBar> bars)
    {
        if (context.CandleIntervalSeconds != 60 || !context.DataTradingPermitted ||
            !context.RegimeTradingPermitted || context.RegimeBias != Direction.Sell ||
            context.AtrPercent <= 0m || bars.Count is < 31 or > 344 ||
            bars[0].OpenTimeUtc.ToOffset(TimeSpan.FromHours(5.5)).TimeOfDay != new TimeSpan(9, 15, 0) ||
            bars[^1].OpenTimeUtc.AddMinutes(1) != context.ObservedAtUtc ||
            bars[^1].OpenTimeUtc - bars[0].OpenTimeUtc != TimeSpan.FromMinutes(bars.Count - 1) ||
            context.CurrentPrice != bars[^1].Close || context.CurrentPrice >= bars[0].Open ||
            context.CurrentPrice >= bars.Take(5).Average(b => b.Open) * .997m ||
            context.CurrentPrice >= context.Vwap)
            return null;

        var i = bars.Count - 1;
        if (!Stall(bars, i, out var high, out var low, out var unit) ||
            context.CurrentPrice - low <= 4m * unit ||
            !Complete(bars) ||
            context.CurrentPrice >= bars.Take(i).Average(b => b.Close) - unit / 2m ||
            bars.Skip(i - 29).Take(24).Any(b => b.High >= high))
            return null;
        for (var j = i - 8; j < i; j++)
            if (Stall(bars, j, out _, out _, out _)) return null;

        var entry = context.CurrentPrice;
        var stop = high + .2m * entry * context.AtrPercent / 100m;
        return new(Guid.NewGuid(), Id, Version, context.InstrumentId, Direction.Sell, SignalEntryType.Market,
            entry, stop, low, (entry - low) / (stop - entry), .60m, context.Regime,
            ["First stall at a fresh rebound high below both session averages."],
            ["Rebound high reclaimed."], context.ObservedAtUtc, context.ObservedAtUtc.AddMinutes(1));
    }

    private static bool Complete(IReadOnlyList<StrategyPriceBar> bars)
    {
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            if (b.OpenTimeUtc != bars[0].OpenTimeUtc.AddMinutes(i) ||
                b.Low <= 0m || b.Low > Math.Min(b.Open, b.Close) || b.High < Math.Max(b.Open, b.Close))
                return false;
        }
        return true;
    }

    public static StructuralReentryDecision CheckReentry(StrategySignal signal,
        IReadOnlyList<StrategyPriceBar> recent, DateTimeOffset? lastExit, bool persistent)
    {
        var normal = StructuralReentryPolicy.Evaluate(recent, signal.Direction, lastExit, persistent,
            relaxedNiftyEntries: true);
        if (normal.Permitted || lastExit is null || signal.StrategyId != Id || signal.Direction != Direction.Sell ||
            recent.Count < 30 || recent[^30].OpenTimeUtc <= lastExit.Value || !Complete(recent) ||
            recent[^1].OpenTimeUtc.AddMinutes(1) != signal.MarketDataTimestampUtc)
            return normal;

        // A completely new 30-minute structure after exit: price ran the
        // previous high and finished back below the entire preceding body.
        var prior = recent[^2];
        var last = recent[^1];
        if (last.High <= prior.High || last.Close >= last.Open ||
            last.Close >= Math.Min(prior.Open, prior.Close))
            return normal;
        return new(true, true, normal.CompletedBarsSinceExit,
            ["A new rebound formed entirely after exit, swept the previous high and closed below its body."]);
    }

    private static bool Stall(IReadOnlyList<StrategyPriceBar> bars, int i,
        out decimal high, out decimal low, out decimal unit)
    {
        high = bars[i].High;
        low = bars[i].Low;
        unit = 0m;
        for (var k = 1; k <= 14; k++)
        {
            var b = bars[i - k];
            unit += b.High - b.Low;
            low = Math.Min(low, b.Low);
            if (k < 6) high = Math.Max(high, b.High);
        }
        unit /= 14m;
        var last = bars[i];
        if (unit <= 0m || high - last.Close >= unit || last.Close - low < 2.5m * unit ||
            last.Close > bars[i - 1].Close || last.Close <= bars[i - 9].Close + unit ||
            Math.Abs(last.Close - last.Open) > .55m * unit)
            return false;
        for (var k = 0; k < 4; k++)
            if (bars[i - k].Close < high - 1.5m * unit) return false;
        return true;
    }

    // Use only support that has actually turned price, not every higher low
    // on the way up. Keep the opening range and the same minimum room test.
    internal static decimal? Room(StrategyEvaluationContext context, decimal risk)
    {
        decimal nearest = context.OpeningRangeLow < context.CurrentPrice ? context.OpeningRangeLow : 0m;
        var bars = context.RecentCandles;
        for (var i = Math.Max(1, bars.Count - 19); i < bars.Count - 1; i++)
        {
            var low = bars[i].Low;
            if (low < context.CurrentPrice && low < bars[i - 1].Low && low <= bars[i + 1].Low)
                nearest = Math.Max(nearest, low);
        }
        return nearest > 0m && risk > 0m ? (context.CurrentPrice - nearest) / risk : null;
    }
}
