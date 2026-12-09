using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Freeze the level before looking at a fill. Never infer a failure from an
// option premium, a forming candle, or a missing/stale cash-index quote.
public sealed record SensexBreakoutAtFill(Direction Side, decimal Level, decimal CandleBoundary, DateTimeOffset SignalClose)
{
    public const string Version = "sensex-resumption-break-and-candle-at-fill-v1";
    public static SensexBreakoutAtFill? Freeze(string strategy, Direction side,
        IReadOnlyList<StrategyPriceBar> bars, int interval)
    {
        if (strategy != "Sensex early pullback resumption" || interval != 60 || bars.Count < 11) return null;
        var start = bars.Count - 11;
        for (var i = start + 1; i < bars.Count; i++)
            if (bars[i].OpenTimeUtc != bars[i-1].OpenTimeUtc.AddMinutes(1)) return null;
        var prior = bars.Skip(start).Take(10);
        var level = side == Direction.Buy ? prior.Max(b => b.High) : prior.Min(b => b.Low);
        if (side == Direction.Buy ? bars[^1].Close <= level : bars[^1].Close >= level) return null;
        return new(side, level, side == Direction.Buy ? bars[^1].Low : bars[^1].High, bars[^1].OpenTimeUtc.AddMinutes(1));
    }

    public bool Lost(HistoricalReplayQuote? spot, DateTimeOffset at)
    {
        if (spot is not { Symbol: "SENSEX", LastPrice: > 0m, SourceAtUtc: { } source } ||
            spot.Source == "CandleCloseProxy") return false;
        var received = spot.SourceReceivedAtUtc ?? spot.AvailableAtUtc;
        if (spot.AvailableAtUtc > at || source < SignalClose || source > received || received > at ||
            at-source > TimeSpan.FromSeconds(5)) return false;
        // A retest inside the old range is common on winning entries. Only
        // invalidate when the entire confirming candle has failed as well.
        return Side == Direction.Buy ? spot.LastPrice < Math.Min(Level, CandleBoundary)
            : spot.LastPrice > Math.Max(Level, CandleBoundary);
    }
}
