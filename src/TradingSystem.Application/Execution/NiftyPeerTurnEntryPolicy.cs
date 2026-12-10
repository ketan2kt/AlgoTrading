using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// No trading mode, broker or order settings here: one completed-bar decision for both paths.
public static class NiftyPeerTurnEntryPolicy
{
    public const string Id = "nifty-fast-peer-turn";
    public sealed record Turn(Direction Direction, int PivotMinute, decimal Pivot, decimal Price, decimal TypicalRange);

    public static Turn? Latest(IReadOnlyList<StrategyPriceBar> bars, DateTimeOffset sessionOpen,
        DateTimeOffset decision, decimal typicalRange, bool requireRepeatedTurns = false)
    {
        if (typicalRange <= 0 || bars.Count is < 1 or > 330 ||
            sessionOpen != IndexEntrySession.Start(DateOnly.FromDateTime(sessionOpen.UtcDateTime)) ||
            decision != sessionOpen.AddMinutes(bars.Count)) return null;
        var low = bars[0].Open;
        var high = low;
        if (low <= 0) return null;
        int lowAt = 0, highAt = 0, side = 0;
        // Confirmation times, not hindsight pivot times. A preceding turn need
        // not itself have qualified on speed or on the two other indexes.
        List<int>? confirmed = requireRepeatedTurns ? [] : null;
        for (int t = 1; t <= bars.Count; t++)
        {
            var bar = bars[t-1];
            if (bar.OpenTimeUtc != sessionOpen.AddMinutes(t-1) || bar.Close <= 0) return null;
            var price = bar.Close;
            if (side <= 0 && price < low) { low = price; lowAt = t; }
            if (side >= 0 && price > high) { high = price; highAt = t; }
            int pivotMinute;
            decimal pivot;
            if (side <= 0 && price-low >= .08m*typicalRange)
            {
                side = 1; pivotMinute = lowAt; pivot = low; high = price; highAt = t;
            }
            else if (side >= 0 && high-price >= .08m*typicalRange)
            {
                side = -1; pivotMinute = highAt; pivot = high; low = price; lowAt = t;
            }
            else continue;
            var distance = side*(price-pivot)/typicalRange;
            if (t != bars.Count)
            {
                if (distance <= .15m) confirmed?.Add(t);
                continue;
            }
            if (distance > .15m || (float)(distance/(t-pivotMinute)) < .027156493f) return null;
            if (confirmed is not null && confirmed.Count(m => m >= pivotMinute-20 && m <= pivotMinute) < 3) return null;
            return new(side == 1 ? Direction.Buy : Direction.Sell, pivotMinute, pivot, price, typicalRange);
        }
        return null;
    }

    public static StrategySignal? Confirm(StrategyEvaluationContext context, Turn turn,
        decimal bankPivot, decimal bankNow, decimal bankRange, decimal sensexPivot, decimal sensexNow, decimal sensexRange)
    {
        if (!context.DataTradingPermitted || !context.RegimeTradingPermitted || context.CandleIntervalSeconds != 60 ||
            context.CurrentPrice != turn.Price || context.TradesByStrategyToday.GetValueOrDefault(Id) >= 3 ||
            Math.Min(bankPivot,bankNow) <= 0 || Math.Min(sensexPivot,sensexNow) <= 0 ||
            Math.Min(bankRange,sensexRange) <= 0 || turn.TypicalRange <= 0) return null;
        var side = turn.Direction == Direction.Buy ? 1 : -1;
        if (!PeersConfirm(turn.Direction,bankPivot,bankNow,bankRange,sensexPivot,sensexNow,sensexRange,out var participation)) return null;
        var target = turn.Pivot+side*.35m*turn.TypicalRange;
        var risk = side*(turn.Price-turn.Pivot);
        if (risk <= 0 || side*(target-turn.Price) <= 0) return null;
        return new(Guid.NewGuid(), Id, "1", context.InstrumentId, turn.Direction, SignalEntryType.Market,
            turn.Price, turn.Pivot, target, side*(target-turn.Price)/risk, context.RegimeConfidence, context.Regime,
            [FormattableString.Invariant($"First confirmed turn from minute {turn.PivotMinute}; both peer marks aligned, mean participation {participation:F4}.")],
            ["The turn's originating pivot no longer holds."],context.ObservedAtUtc,context.ObservedAtUtc.AddMinutes(1));
    }

    public static bool PeersConfirm(Direction direction, decimal pivotA, decimal nowA, decimal rangeA,
        decimal pivotB, decimal nowB, decimal rangeB, out decimal participation)
    {
        participation = 0;
        if (Math.Min(pivotA,nowA)<=0 || Math.Min(pivotB,nowB)<=0 || Math.Min(rangeA,rangeB)<=0) return false;
        participation=(direction==Direction.Buy?1:-1)*((nowA-pivotA)/rangeA+(nowB-pivotB)/rangeB)/2;
        return (float)participation >= .099802166f;
    }
}
