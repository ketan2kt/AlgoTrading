using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// This is an entry decision, not a change to the option's protective prices.
public sealed record SensexContinuationHold(DateTimeOffset CandleTimeUtc, Direction Side,
    decimal Reclaim, decimal Room, decimal EstimatedNetReward, decimal InitialRisk);

public static class SensexContinuationEntryPolicy
{
    public const string Version = "sensex-continuation-reclaim-v1";
    public const string Deferred = "SensexContinuationDeferred";
    public const string Waiting = "SensexContinuationAwaitingReclaim";
    private const decimal PremiumPerSpotPoint = .50m;
    private const decimal SlippagePerSide = .0005m;

    public static SensexContinuationHold? Assess(string strategy, Direction side,
        IReadOnlyList<StrategyPriceBar> bars, decimal? bid, decimal? offer, decimal stop, int quantity)
    {
        if (strategy != DirectionalParticipationPolicy.SensexStrategy || bars.Count < 31 ||
            bid is not > 0m || offer is not > 0m || bid > offer || quantity <= 0 ||
            stop <= 0m || stop >= offer) return null;
        var window = bars.TakeLast(31).ToArray();
        for (var i = 1; i < window.Length; i++)
            if (window[i].OpenTimeUtc != window[i - 1].OpenTimeUtc.AddMinutes(1)) return null;

        // The fresh extreme must have failed on its own close. Ordinary
        // pullbacks following an accepted break keep their existing route.
        var call = side == Direction.Buy;
        var sign = call ? 1m : -1m;
        decimal Edge(StrategyPriceBar bar) => call ? bar.High : -bar.Low;
        var rejected = window[^4];
        var close = window[^1].Close;
        var reclaim = call ? rejected.Low : rejected.High;
        if (sign * (close - window[^16].Close) <= 0m || sign * (close - reclaim) >= 0m ||
            Edge(rejected) <= Edge(window[^3]) || Edge(window[^3]) <= Edge(window[^2]) ||
            Edge(window[^2]) <= Edge(window[^1])) return null;
        var previous = window.Take(27).Max(Edge);
        if (Edge(rejected) <= previous || sign * rejected.Close > previous) return null;

        // Near-money sensitivity is a proxy, not a broker Greek. Credit
        // only the move back to the rejected level; pay the actual spread.
        var room = Edge(rejected) - sign * close;
        var buy = offer.Value;
        var sell = bid.Value + room * PremiumPerSpotPoint;
        var costs = PaperTradingCostModel.CalculateOptionCharges([
            new(PaperOptionTransactionSide.Buy, buy, quantity),
            new(PaperOptionTransactionSide.Sell, sell, quantity)], "BSE").Total;
        var reward = (sell * (1m - SlippagePerSide) - buy * (1m + SlippagePerSide)) * quantity - costs;
        var risk = (buy - stop) * quantity;
        return reward < risk ? new(window[^1].OpenTimeUtc, side, reclaim, room, reward, risk) : null;
    }

    // Reconstruct every intervening close, including minutes with no signal.
    // A later relapse cannot reactivate an already released hold.
    public static bool BlocksRetry(SensexContinuationHold? hold, string strategy, Direction side,
        IReadOnlyList<StrategyPriceBar> bars)
    {
        if (hold is null || hold.Side != side || strategy != DirectionalParticipationPolicy.SensexStrategy ||
            bars.Count == 0 || bars[^1].OpenTimeUtc < hold.CandleTimeUtc ||
            bars[^1].OpenTimeUtc.UtcDateTime.Date != hold.CandleTimeUtc.UtcDateTime.Date) return false;
        var sign = side == Direction.Buy ? 1m : -1m;
        for (int i = bars.Count - 1; i >= 0 && bars[i].OpenTimeUtc > hold.CandleTimeUtc; i--)
        {
            if (sign * (bars[i].Close - hold.Reclaim) >= 0m) return false;
            if (i >= 15 && bars[i - 15].OpenTimeUtc == bars[i].OpenTimeUtc.AddMinutes(-15) &&
                sign * (bars[i].Close - bars[i - 15].Close) <= 0m) return false;
        }
        return true;
    }
}
