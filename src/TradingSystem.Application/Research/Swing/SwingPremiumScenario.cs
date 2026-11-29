namespace TradingSystem.Application.Research.Swing;

public sealed record SwingPremiumScenario(decimal ReferenceVolatility, int CalendarDaysHeld,
    decimal? SpotForDouble, decimal? SpotForTriple, decimal? SpotForDoubleAfterVolatilityDrop, string Assumptions)
{
    // A transparent zero-carry reference scenario, NOT broker IV or a probability forecast.
    // No interest/dividend prediction is silently inserted into the signal engine.
    public static SwingPremiumScenario? Calculate(decimal spot, decimal strike, decimal premium, int dte, bool call)
    {
        if (spot <= 0 || strike <= 0 || premium <= 0 || dte < 2) return null;
        var s = (double)spot; var k = (double)strike; var p = (double)premium; var t = dte / 365d;
        if (p <= Math.Max(call ? s - k : k - s, 0) || p >= (call ? s : k)) return null;
        double lo = .0001, hi = 5;
        if (Price(s, k, t, hi, call) < p) return null;
        for (var i = 0; i < 80; i++) { var mid = (lo + hi) / 2; if (Price(s, k, t, mid, call) < p) lo = mid; else hi = mid; }
        var vol = (lo + hi) / 2; var held = Math.Min(7, dte - 1); var remaining = (dte - held) / 365d;
        decimal? Required(double target, double sigma)
        {
            double low = .0001, high = Math.Max(s, k) * 8;
            if (call ? Price(high, k, remaining, sigma, true) < target : Price(low, k, remaining, sigma, false) < target) return null;
            for (var i = 0; i < 80; i++)
            {
                var mid = (low + high) / 2;
                if (call ? Price(mid, k, remaining, sigma, true) < target : Price(mid, k, remaining, sigma, false) > target) low = mid;
                else high = mid;
            }
            return decimal.Round((decimal)((low + high) / 2), 2);
        }
        return new((decimal)vol, held, Required(p * 2, vol), Required(p * 3, vol), Required(p * 2, vol * .8),
            "Zero carry Black-Scholes reference fitted to prior close; constant volatility and 20% relative volatility-drop scenarios; not quoted IV, odds or a target forecast.");
    }

    private static double Price(double s, double k, double t, double v, bool call)
    {
        var d1 = (Math.Log(s / k) + v * v * t / 2) / (v * Math.Sqrt(t)); var d2 = d1 - v * Math.Sqrt(t);
        return call ? s * Cdf(d1) - k * Cdf(d2) : k * Cdf(-d2) - s * Cdf(-d1);
    }
    private static double Cdf(double x)
    {
        var t = 1 / (1 + .2316419 * Math.Abs(x));
        var tail = .3989422804014327 * Math.Exp(-x * x / 2) * t *
            (.319381530 + t * (-.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
        return x >= 0 ? 1 - tail : tail;
    }
}
