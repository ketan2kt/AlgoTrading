namespace TradingSystem.Application.Execution.SensexContinuation;

// Frozen at the start of the first watch. The choice cannot change in response to
// the next candle, a missing offer, or the eventual outcome of a different strike.
internal sealed record RecoveryStrike(int Strike, decimal Price, decimal Unit, double MeanVolume,
    double MinimumVolume, double Volume, double Paid, double Body, double Delta, double Curve, decimal SourceUnit)
{
    internal static RecoveryStrike? Select(SessionData data, int minute, int side, int watch)
    {
        var spot = data.Cash[minute - 1].Close;
        int atm = (int)decimal.Round(spot / 100, MidpointRounding.AwayFromZero) * 100;
        Premium At(int strike) =>
            data.Chain.TryGetValue(side * strike, out var path) && path.Length >= minute
                ? path[minute - 1] : default;

        var baseline = At(watch);
        if (!baseline.Valid || baseline.Volume < 100) return null;
        int selected = watch;
        double best = double.MaxValue;
        double delta = double.NaN, curve = double.NaN;
        for (var j = -3; j <= 3; j++)
        {
            var k = atm - side * j * 100;
            var p = At(k);
            var outer = At(k + side * 100);
            var inner = At(k - side * 100);
            if (!p.Valid || !outer.Valid || !inner.Valid) continue;
            // Use the same floating-point features as the fitted model.
            // All execution prices, limits and trigger rounding stay decimal.
            var left = ((double)p.Close - (double)outer.Close) / 100;
            var right = ((double)inner.Close - (double)p.Close) / 100;
            var response = (left + right) / 2;
            var bend = right - left;
            if (k == watch && best == double.MaxValue)
                (delta, curve) = (response, bend);
            var time = (double)p.Close - Math.Max(0, side * ((double)spot - k));
            if (!p.Liquid || p.Volume < 200 || time <= 0 ||
                p.Close / baseline.Close is < .5m or > 1.5m ||
                left is < .01 or > .99 || right is < .01 or > .99 ||
                bend is < -.05 or > .45 || response is < .45 or > .80) continue;
            var cost = time / response;
            if (cost < best || (cost == best && k == watch))
            {
                selected = k;
                best = cost;
                (delta, curve) = (response, bend);
            }
        }

        var path = data.Chain[side * selected];
        var history = path[(minute - 10)..minute].Where(p => p.Valid && p.Volume > 0).ToArray();
        if (history.Length == 0) return null;
        var unit = history.Average(p => p.High - p.Low);
        if (unit <= 0) return null;
        var last = path[minute - 1];
        var sourceUnit = data.Chain[side * watch][(minute - 10)..minute]
            .Where(p => p.Valid && p.Volume > 0).Average(p => p.High - p.Low);
        return new(selected, last.Close, unit, (double)history.Average(p => p.Volume),
            (double)history.Min(p => p.Volume), (double)last.Volume,
            (double)(history.Sum(p => p.Close * p.Volume) / history.Sum(p => p.Volume)),
            (double)history.Average(p => decimal.Abs(p.Close - p.Open)), delta, curve, sourceUnit);
    }
}
