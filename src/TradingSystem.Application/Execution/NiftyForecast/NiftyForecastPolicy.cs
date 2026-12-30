using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record NiftyForecastLeg(decimal Close, long Volume, decimal? OpenInterest);
public sealed record NiftyForecastDay(decimal Open, decimal High, decimal Low, decimal Close);
public sealed record NiftyForecastInput(
    StrategyPriceBar[] Nifty, StrategyPriceBar[] Sensex, NiftyForecastDay[] PriorDays,
    decimal PriorSensexClose, int DaysToExpiry, decimal Strike,
    IReadOnlyDictionary<(int Wing, bool Call, int Ago), NiftyForecastLeg> Chain);
public sealed record NiftyForecastPick(string Id, Direction Side, double Value, string Source);

public static class NiftyForecastPolicy
{
    public const string Interest = "nifty-oi-cutoff";
    public const string Forecast = "nifty-payoff-forecast";
    public const string Version = "2026q4-v1";
    // Load the exact same immutable weights used by Prepare/Select. No
    // evaluation, orders, database access or synthetic inputs at startup.
    public static void WarmModel() => _ = ForecastModels.Current;
    public static bool Owns(string strategyId) => StrategyEvaluationContext.SetupId(strategyId) is Forecast or Interest;

    public static PaperExitReason Exit(decimal bid, decimal stop, decimal planTarget, TimeOnly localTime,
        TimeOnly forcedExit, bool fresh, bool manual, bool kill) =>
        NiftyOpenPositionDecisionPolicy.ResolveExit(Direction.Buy, bid, stop, planTarget, localTime,
            forcedExit < new TimeOnly(15, 15) ? forcedExit : new TimeOnly(15, 15), fresh, true,
            manual, kill, false, false, false);

    public static bool CanEnter(int trades, int additions, int forecasts, bool isForecast,
        DateTimeOffset? lastExit, DateTimeOffset fill)
    {
        if (trades >= 9 || additions >= 3 || isForecast && forecasts >= 1) return false;
        return !CoolingDown(lastExit, fill);
    }

    public static bool CoolingDown(DateTimeOffset? lastExit, DateTimeOffset fill) =>
        lastExit is { } last && fill - last.AddTicks(-last.Ticks % TimeSpan.TicksPerMinute) < TimeSpan.FromMinutes(6);

    public static decimal Strike(decimal price) =>
        Math.Round(price / 50m, MidpointRounding.AwayFromZero) * 50m;

    public static bool? RequiresInventory(NiftyForecastInput input) =>
        Prepare(input)?.Inventory;

    private static (bool Inventory, Dictionary<string, double> Inputs)? Prepare(NiftyForecastInput input)
    {
        int count = input.Nifty.Length;
        if (count is < 15 or >= 344 || count != input.Sensex.Length ||
            input.DaysToExpiry < 1 || input.PriorSensexClose <= 0 ||
            input.Strike != Strike(input.Nifty[^1].Close) || input.PriorDays.Length < 12 ||
            input.PriorDays.Any(d => d.High <= d.Low || d.Low <= 0 || d.Close <= 0 || d.Open <= 0))
            return null;
        var start = input.Nifty[0].OpenTimeUtc;
        if (start.ToOffset(TimeSpan.FromHours(5.5)).TimeOfDay != new TimeSpan(9, 15, 0)) return null;
        foreach (var session in new[] { input.Nifty, input.Sensex })
            for (int i = 0; i < count; i++)
            {
                var b = session[i];
                if (b.OpenTimeUtc != start.AddMinutes(i) || b.Low <= 0 || b.Low > Math.Min(b.Open, b.Close)
                    || b.High < Math.Max(b.Open, b.Close) || b.Volume < 0) return null;
            }

        var pack = ForecastModels.Current;
        var n = new Bars(input.Nifty);
        var s = new Bars(input.Sensex);
        var x = new Dictionary<string, double> { ["clock"] = count - 1, ["dte"] = input.DaysToExpiry };
        Market(x, n, "", (double)input.PriorDays[^1].Close);
        Market(x, s, "peer", (double)input.PriorSensexClose);
        double Power(Bars b) => b.Avg(12, i => Math.Pow(b.Return(i), 2));
        x["peercoupling"] = n.Avg(12, i => n.Return(i) * s.Return(i)) / Math.Max(1e-12, Math.Sqrt(Power(n) * Power(s)));
        x["relativeRisk"] = x["rv12"] / Math.Max(1e-8, x["peerrv12"]);
        return (pack.Travel.Predict(x.ToDictionary(p => p.Key, p => (double)(float)p.Value)) >= pack.Cut, x);
    }

    public static NiftyForecastPick? Select(NiftyForecastInput input)
    {
        var ce = Leg(input, 0, true, 0);
        var pe = Leg(input, 0, false, 0);
        if (ce is null || pe is null || Prepare(input) is not { } prepared) return null;
        var pack = ForecastModels.Current;
        var n = new Bars(input.Nifty);
        if (prepared.Inventory)
        {
            var oi = Inventory(input);
            var side = oi is not null ? pack.Interest.Predict(oi) :
                pack.Tilt.Predict(Tilt(input, n, prepared.Inputs, ce, pe));
            return !double.IsFinite(side) || side == 0 ? null :
                new(Interest, side > 0 ? Direction.Buy : Direction.Sell, side, oi is null ? "Tilt" : "Interest");
        }

        if (ce.Volume < 650 || pe.Volume < 650) return null;
        var inputs = Payoff(input, n, new Bars(input.Sensex));
        double call = pack.Score.Predict(inputs, 1), put = pack.Score.Predict(inputs, 2);
        if (call == put || Math.Max(call, put) < .05) return null;
        return new(Forecast, call > put ? Direction.Buy : Direction.Sell, Math.Max(call, put), "Payoff");
    }

    private static NiftyForecastLeg? Leg(NiftyForecastInput input, int wing, bool call, int ago) =>
        input.Chain.GetValueOrDefault((wing, call, ago)) is { Volume: > 0, Close: > 0 } bar ? bar : null;

    private sealed class Bars(StrategyPriceBar[] candles)
    {
        public int T => candles.Length - 1;
        public double Open => (double)candles[0].Open;
        public double C(int i = 0) => (double)candles[Math.Max(T - i, 0)].Close;
        public double H(int i = 0) => (double)candles[Math.Max(T - i, 0)].High;
        public double L(int i = 0) => (double)candles[Math.Max(T - i, 0)].Low;
        public double V(int i) => (double)candles[T - i].Volume;
        public double Range(int i) => H(i) - L(i);
        public double Change(int i) => C(i) - C(i + 1);
        public double Return(int i) => Change(i) / C(i);
        public double Disp(int i) => C() - C(i);
        public double Abs(int i) => Math.Abs(Change(i));
        public double Avg(int width, Func<int, double> value) => Enumerable.Range(0, Math.Min(width, T + 1)).Average(value);
        public double Peak(int offset, int width) => Enumerable.Range(offset, Math.Min(width, T + 1 - offset)).Max(H);
        public double Floor(int offset, int width) => Enumerable.Range(offset, Math.Min(width, T + 1 - offset)).Min(L);
    }

    private static void Market(Dictionary<string, double> x, Bars b, string prefix, double prior)
    {
        double c = b.C(), high = b.Peak(0, b.T + 1), low = b.Floor(0, b.T + 1);
        double unit = Math.Max(.05, b.Avg(15, b.Range));
        void Put(string name, double value) => x[prefix + name] = value;
        void Trend(string name, double value) => x["trend_" + prefix + name] = value;
        double flip = b.Avg(15, i => b.Change(i) * b.Change(i + 1) < 0 ? 1 : 0);
        Put("gap", Math.Abs(b.Open - prior) / b.Open);
        Put("range", (high - low) / c);
        Put("absDay", Math.Abs(c - b.Open) / c);
        Put("flip", flip);
        foreach (int w in new[] { 3, 12, 30, 60 })
        {
            Put("rv" + w, Math.Sqrt(b.Avg(w, i => Math.Pow(b.Change(i), 2))) / c);
            Put("spread" + w, b.Avg(w, b.Range) / c);
            Put("eff" + w, Math.Abs(b.Disp(w)) / Math.Max(.05, b.Avg(w, b.Abs) * Math.Min(w, b.T + 1)));
        }
        Put("volratio", b.Avg(30, b.V) > 0 ? b.Avg(3, b.V) / Math.Max(b.Avg(30, b.V), 1) : double.NaN);
        Put("burst", b.Avg(3, b.Range) / Math.Max(.05, b.Avg(30, b.Range)));
        Trend("gap", (b.Open - prior) / unit);
        Trend("day", (c - b.Open) / unit);
        Trend("position", (2 * c - high - low) / unit);
        Trend("pos", (2 * c - b.H() - b.L()) / Math.Max(b.Range(0), .05));
        Trend("size", b.Range(0) / unit);
        Trend("vol", unit / c * 1e4);
        Trend("freq", b.Avg(5, i => Math.Sign(b.Change(i))));
        Trend("churn", flip);
        bool valid = b.V(0) > 0 && b.Avg(15, i => b.V(i) > 0 ? 1 : 0) >= .66;
        Trend("volume", valid ? b.V(0) / Math.Max(1, b.Avg(15, b.V)) : double.NaN);
        Trend("rotation", valid ? b.Avg(5, i => b.V(i) * Math.Sign(b.Change(i))) / Math.Max(1, b.Avg(5, b.V)) : double.NaN);
        Trend("volImpulse", valid ? b.Avg(3, b.V) / Math.Max(1, b.Avg(15, b.V)) : double.NaN);
        double vwap = b.Avg(b.T + 1, i => (b.H(i) + b.L(i) + b.C(i)) * b.V(i) / 3) / b.Avg(b.T + 1, b.V);
        Trend("vwap", valid ? (c - vwap) / unit : double.NaN);
        foreach (int w in new[] { 1, 3, 5, 10, 15, 30, 60 })
        {
            Trend("vel" + w, b.Disp(w) / unit);
            if (w > 1) Trend("eff" + w, b.Disp(w) / Math.Max(.05, w * b.Avg(w, b.Abs)));
            if (w is not (5 or 15)) continue;
            double h = b.Peak(1, w), l = b.Floor(1, w);
            Trend("sweep" + w, (Math.Max(b.H() - h, 0) - Math.Max(l - b.L(), 0)) / unit);
            Trend("width" + w, (h - l) / unit);
            Trend("loc" + w, (2 * c - h - l) / unit);
        }
        Trend("accel", (b.Change(0) - b.Change(1)) / unit);
    }

    private static Dictionary<string, double> Tilt(NiftyForecastInput input, Bars n, Dictionary<string, double> x,
        NiftyForecastLeg ce, NiftyForecastLeg pe)
    {
        foreach (var key in new[] { "vel1", "vel3", "vel5", "vel15", "day", "pos", "vol", "loc15", "sweep5" })
            x["trend_lead" + key] = x["trend_peer" + key] - x["trend_" + key];
        double sum = (double)(ce.Close + pe.Close), price = sum / 2;
        double hurdle = 2 * (Math.Max(.1 * price, 5000d / 650) + 65d / 650 + Math.Max(.1, .001 * price) + .0027 * price);
        var prevC = Leg(input, 0, true, 5);
        var prevP = Leg(input, 0, false, 5);
        x["trend_clock"] = n.T;
        x["distance"] = (n.C() - (double)input.Strike) / 50;
        x["premium"] = (float)(price / n.C());
        x["ivTime"] = (float)(price / n.C() / Math.Sqrt(input.DaysToExpiry + (375 - n.T) / 375d));
        x["ivShift"] = prevC is null || prevP is null ? double.NaN : (float)(sum / (double)(prevC.Close + prevP.Close) - 1);
        x["turnover"] = prevC is null || prevP is null ? double.NaN : (float)((double)(ce.Volume + pe.Volume) / (prevC.Volume + prevP.Volume));
        x["skew"] = (float)(Math.Abs((double)(ce.Close - pe.Close)) / sum);
        x["rangeRoom"] = (float)(x["rv12"] * n.C() * Math.Sqrt(20) / hurdle);
        return x;
    }

    // Use two already closed inventory snapshots six minutes apart. Never
    // substitute a current chain reading for either delayed observation.
    private static Dictionary<string, double>? Inventory(NiftyForecastInput input)
    {
        var rows = new List<(int Wing, double Call, double Put, double NewC, double NewP)>();
        for (int j = -2; j <= 2; j++)
        {
            double Oi(bool call, int ago) => (double)(Leg(input, j, call, ago)?.OpenInterest ?? 0);
            double c = Oi(true, 3), p = Oi(false, 3), c0 = Oi(true, 9), p0 = Oi(false, 9);
            if (Math.Min(Math.Min(c, p), Math.Min(c0, p0)) <= 0) continue;
            rows.Add((j, c, p, Math.Log(c / c0), Math.Log(p / p0)));
        }
        if (rows.Count < 3 || !rows.Any(a => a.Wing == 0) || rows[0].Wing >= 0 || rows[^1].Wing <= 0) return null;
        double calls = rows.Where(a => a.Wing >= 0).Average(a => a.NewC);
        double puts = rows.Where(a => a.Wing <= 0).Average(a => a.NewP);
        return new()
        {
            ["newc"] = rows.Average(a => a.NewC),
            ["newp"] = rows.Average(a => a.NewP),
            ["ratio"] = rows.Average(a => Math.Log(a.Put / a.Call)),
            ["change"] = rows.Average(a => a.NewP - a.NewC),
            ["act"] = rows.Average(a => Math.Abs(a.NewC) + Math.Abs(a.NewP)),
            ["dte"] = input.DaysToExpiry,
            ["center"] = rows.Sum(a => a.Wing * (a.Call + a.Put)) / rows.Sum(a => a.Call + a.Put),
            ["putCall"] = Math.Log(rows.Sum(a => a.Put) / rows.Sum(a => a.Call)),
            ["wall"] = rows.MaxBy(a => a.Call).Wing + rows.MaxBy(a => a.Put).Wing,
            ["callBuild"] = calls,
            ["putBuild"] = puts,
            ["wings"] = puts - calls,
            ["n"] = rows.Count,
            ["fresh"] = rows.Any(a => a.NewC != 0 || a.NewP != 0) ? 1 : 0
        };
    }

    private static Dictionary<string, double> Payoff(NiftyForecastInput input, Bars n, Bars s)
    {
        var days = input.PriorDays.TakeLast(12).ToArray();
        var last = days[^1];
        double atr = days.Average(d => (double)(d.High - d.Low));
        double unit = Math.Max(.01, n.Avg(14, n.Range)), c = n.C();
        var x = new Dictionary<string, double>
        {
            ["clock"] = n.T,
            ["vol"] = unit / c,
            ["gap"] = (n.Open - (double)last.Close) / atr,
            ["move"] = (c - n.Open) / atr,
            ["PDH"] = (c - (double)last.High) / unit,
            ["PDL"] = (c - (double)last.Low) / unit,
            ["yReturn"] = (double)(last.Close - last.Open) / atr,
            ["weekday"] = ((int)input.Nifty[0].OpenTimeUtc.DayOfWeek + 6) % 7,
            ["cycle"] = atr / c,
            ["oppositeGap"] = (n.Open - (double)last.Close) / c - (s.Open - (double)input.PriorSensexClose) / s.C(),
            ["priorRange"] = (double)(last.High - last.Low) / atr,
            ["weekHigh"] = (c - (double)days.TakeLast(5).Max(d => d.High)) / unit,
            ["weekLow"] = (c - (double)days.TakeLast(5).Min(d => d.Low)) / unit,
            ["overH"] = (n.Peak(0, n.T + 1) - (double)last.High) / unit,
            ["overL"] = (n.Floor(0, n.T + 1) - (double)last.Low) / unit,
            ["barClose"] = (c - n.L()) / Math.Max(.01, n.Range(0))
        };
        foreach (int w in new[] { 2, 6, 12, 30, 60 })
        {
            double peer = s.Disp(w) / s.C(w);
            x["skew" + w] = (n.Disp(w) / n.C(w) - peer) * 1e4;
            x["ret" + w] = n.Disp(w) / unit;
            x["peer" + w] = peer * 1e4;
            x["path" + w] = n.Disp(w) / Math.Max(.05, n.Avg(w, n.Abs) * w);
        }

        foreach (int w in new[] { 12, 35 })
        {
            double hi = n.Peak(2, w), lo = n.Floor(2, w);
            x["hi" + w] = (c - hi) / unit;
            x["hipoke" + w] = (n.Peak(0, 2) - hi) / unit;
            x["lo" + w] = (c - lo) / unit;
            x["lopoke" + w] = (n.Floor(0, 2) - lo) / unit;
        }
        double Price(int wing, bool call, int ago) => Leg(input, wing, call, ago) is { } option ?
            (double)option.Close : double.NaN;
        foreach (int j in new[] { 0, 2, 6, 12 })
        {
            double call = Price(0, true, j), put = Price(0, false, j);
            x["straddle" + j] = (call + put) / c;
            x["basis" + j] = ((double)input.Strike + call - put - n.C(j)) / unit;
        }
        foreach (var (wing, name) in new[] { (-1, "left"), (1, "right"), (0, "shock") })
        {
            double Change(bool call) => Price(wing, call, 0) - Price(wing, call, 2);
            x[name] = (Change(true) - Change(false)) / unit - x["ret2"];
        }
        double Volume(bool call, int ago) => Leg(input, 0, call, ago)?.Volume ?? 0;
        double Flow(bool call) => Math.Log((1 + Volume(call, 0)) / (1 + Enumerable.Range(1, 12).Average(j => Volume(call, j))));
        x["flow"] = Flow(true) - Flow(false);
        x["bend"] = x["straddle0"] / x["straddle6"] - 1;
        x["exp"] = input.DaysToExpiry;
        x["strikerel"] = (c - (double)input.Strike) / unit;
        x["optionCost"] = .1 * (Price(0, true, 0) + Price(0, false, 0)) / unit;
        return x;
    }
}
