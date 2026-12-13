using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// A failed break on unusually heavy activity in the leader basket.
// This is evidence about price acceptance, not a classification of individual trades.
public static class PeerTurnAbsorptionPolicy
{
    public const int Minutes = 10;
    public const int Banks = 5;
    public const int Leaders = 10;

    public static bool Rejected(IReadOnlyList<StrategyPriceBar> bars, Direction direction,
        DateTimeOffset end, int leaders, int firstSurges, int lastSurges)
    {
        if (leaders is not (Banks or Leaders) || firstSurges < 0 || lastSurges < 0 ||
            firstSurges > leaders || lastSurges > leaders || bars.Count < 5 ||
            direction is not (Direction.Buy or Direction.Sell)) return false;
        for (var i = 1; i <= 5; i++)
            if (bars[^i].OpenTimeUtc != end.AddMinutes(-i)) return false;

        var call = direction == Direction.Buy;
        decimal Extreme(StrategyPriceBar b) => call ? b.High : -b.Low;
        var level = Math.Max(Extreme(bars[^5]), Math.Max(Extreme(bars[^4]), Extreme(bars[^3])));
        if ((call ? bars[^1].Close : -bars[^1].Close) > level) return false;
        return firstSurges * 10 >= 3 * leaders && Extreme(bars[^2]) > level ||
               lastSurges * 10 >= 3 * leaders && Extreme(bars[^1]) > level;
    }
}
