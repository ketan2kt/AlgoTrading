using TradingSystem.Application.Execution;
using TradingSystem.Application.Execution.SensexContinuation;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;
using static TradingSystem.Application.Execution.MarketOptionPositionPolicy;
using static TradingSystem.Application.Execution.PaperOptionTransactionSide;
using System.Globalization;
using B = TradingSystem.Application.Strategies.StrategyPriceBar;
using G = TradingSystem.Application.Execution.ProfessionalTradeRegime;
using System.Collections.Concurrent;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
if (args is ["validate", var file, var from])
{
    var start = DateOnly.ParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    using var input = File.OpenRead(file);
    var model = ContinuationForecast.Load(input);
    if (!model.Supports(start.AddDays(-1)) || model.Supports(start.AddMonths(6)) ||
        Enumerable.Range(0, 6).Any(i => !model.Supports(start.AddMonths(i))))
        throw new InvalidDataException("Forecast did not roll forward by exactly six months.");
    return;
}

// Generate the three original Study 32 targets with the application exit and cost policies.
var col = File.ReadLines("sensex.csv").Select(a => a.Split(',')).GroupBy(z => I(z[0])).ToDictionary(g => g.Key, g => g.Select(z => new B(DateTimeOffset.FromUnixTimeSeconds(g.Key + I(z[1]) * 60), D(z[2]), D(z[3]), D(z[4]), D(z[5]))).ToArray());

var eligible = File.ReadLines("days.csv").Skip(1).Select(z => z.Split(',')).Where(z => I(z[2]) >= 355).Select(z => I(z[1])).ToHashSet();

var plan = ExitPlan("sensex", "Sensex trend zone retest");
int I(string a) => int.Parse(a, CultureInfo.InvariantCulture);
decimal D(string a) => decimal.Parse(a, CultureInfo.InvariantCulture);
decimal Slip(decimal v, int side, int sc) => (side > 0 ? decimal.Ceiling((v + Math.Max(.05m, (sc == 1 ? .001m : .0005m) * v)) * 20) : decimal.Floor((v - Math.Max(.05m, (sc == 1 ? .001m : .0005m) * v)) * 20)) / 20m;
IEnumerable<(int day, Dictionary<int, Bar[]> q)> ReadData()
{
    Dictionary<int, Bar[]> book = new();
    int d = -1;
    foreach (var line in File.ReadLines("opt.csv"))
    {
        var z = line.Split(','); int day = I(z[0]);
        if (!eligible.Contains(day)) continue;
        if (day != d) { if (d != -1) yield return (d, book); book = new(); d = day; }
        int k = I(z[1]) * I(z[2]), r = I(z[4]);
        if (!book.TryGetValue(k, out var path)) book[k] = path = new Bar[375];
        path[r] = new Bar(D(z[5]), D(z[6]), D(z[7]), D(z[8]), D(z[9]), D(z[10]));
    }
    if (d != -1) yield return (d, book);
}
var orderchunks = new ConcurrentBag<string>();
var chunks = new ConcurrentBag<string>();
int count = 0;
Parallel.ForEach(ReadData(), new ParallelOptions { MaxDegreeOfParallelism = 5 }, item =>
{
    var (day, q) = item; if (!col.TryGetValue(day, out var bars)) return;
    if (bars.Length != 375 || bars.Where((bar, i) => bar.OpenTimeUtc.ToUnixTimeSeconds() != day + 60 * i).Any()) return;
    var clips = Enumerable.Range(0, 375).Select(i => bars[Math.Max(0, i - 30)..i]).ToArray();
    DateTimeOffset Time(int t) => DateTimeOffset.FromUnixTimeSeconds(day + t * 60);
    Dictionary<(int, int), UnderlyingTrendInvalidationResult> cached = new();
    UnderlyingTrendInvalidationResult Inv(int i, int w, int r)
    {
        if (i - r < 2) return new(false, 0, []);
        if (!cached.TryGetValue((i, w), out var inv)) cached[(i, w)] = inv = Invalidation(clips[i], w == 1 ? Direction.Buy : Direction.Sell, Time(r), Time(i), 60, 12, .55m, 3);
        return inv;
    }
    Result Sim(int r, int w, int m, Bar[] qs, int kind, int sc)
    {
        var op = qs[r].o; int start = 1;
        if (kind != 0)
        {
            var a = qs[(r - 10)..r]; if (a.Any(t => t.o <= 0)) return default;
            var riskunit = a.Average(t => t.h - t.l);
            var mark = decimal.Floor((a[^1].c + (kind == 1 ? -.65m : .40m) * riskunit) * 20) / 20;
            if (kind == 1)
            {
                if (qs[r].l > mark - Math.Max(.10m, mark * .0005m)) return default;
                if (op > mark) start = 1 + m; op = Math.Min(op, mark);
            }
            else
            {
                if (qs[r].h < mark) return default;
                if (op < mark) start = 2 - m; op = Math.Max(op, mark);
            }
        }
        if (sc == 2) { r++; if (r >= 345) return default; op = qs[r].o; start = 1; }
        if (op <= 0) return default; var entry = Slip(op, 1, sc); var (stop, target) = SensexOptionAdmissionPolicy.ProtectivePrices(entry, 10, .05m);
        decimal risk = entry - stop, peak = entry, gross = 0;
        var side = w == 1 ? Direction.Buy : Direction.Sell; int qty = 200; var tx = new List<PaperOptionTransaction> { new(Buy, entry, qty) };
        for (int i = r; i <= 360; i++)
        {
            var b = qs[i]; if (b.o <= 0) return default;
            var inv = Inv(i, w, r);
            for (int j = i == r ? start : 0; j < 4; j++)
            {
                var px = j == 0 ? b.o : j == 3 ? b.c : (j - 1 == m ? b.l : b.h);
                bool prior = px <= stop; bool force = i >= 360;
                peak = Math.Max(peak, px);
                var run = DifferentiatedRunnerPolicy.Eligible(!force && !prior && !inv.ShouldExit, 200, qty, qty < 200, inv.RunnerStructureIntact, (peak - entry) / risk);
                stop = ProtectedStop(Direction.Buy, entry, risk, peak, stop, qty, plan, "BSE", run);
                bool exit = false, prot = false;
                if (!prior && !force) (exit, prot, stop) = Reversal("sensex", inv, Direction.Buy, entry, px, stop, true, .80m, .05m);
                var time = Time(i).AddSeconds(j * 15);
                bool failed = px > stop && !exit && !force && FailedSetupExitPolicy.IsAdverseCandidate(entry, px, risk, peak, Time(r), time)
                && FailedSetupExitPolicy.EvaluateForMarket("sensex", "Sensex trend zone retest", side, entry, px, risk, peak, Time(r), time, clips[i][^1].Close, time, clips[i], 60, 12).ShouldExit;
                bool cont = px >= target && !force && !exit && !prot && (run || FreshContinuation(clips[i], side, time, time, 60, 12));
                var dec = Decide(Direction.Buy, px, entry, stop, target, risk, qty, 20, plan, false, exit, failed, cont, force, true, qty < 200);
                var amt = dec.ExitReason != null ? qty : dec.PartialQuantity;
                if (amt > 0)
                {
                    px = Slip(j == 0 || sc == 3 ? px : dec.ExitReason == "StopLossHit" ? stop : dec.ExitReason == "TargetHit" || dec.PartialQuantity > 0 ? target : px, -1, sc); tx.Add(new(Sell, px, amt)); gross += (px - entry) * amt; qty -= amt;
                    if (qty == 0) { var fee = PaperTradingCostModel.CalculateOptionCharges(tx, "BSE").Total; return new(i, dec.ExitReason!, entry, gross, fee, gross - fee); }
                }
            }
        }
        return default;
    }
    {
        var orders = new System.Text.StringBuilder();
        var lines = new System.Text.StringBuilder();
        decimal Ema(B[] a, int period)
        {
            var v = a[0].Close; var alpha = 2m / (period + 1);
            for (int it = 1; it < a.Length; it++) v += alpha * (a[it].Close - v); return v;
        }
        for (int r = 16; r < 345; r++)
        {
            var prev = bars[Math.Max(0, r - 40)..r];
            var reference = prev.Average(b => (b.High + b.Low + b.Close) / 3);
            var st = MarketStateRouterV2.Analyze(prev, reference, Ema(prev, 9), Ema(prev, 21));
            var regime = ProfessionalTradeFramework.Map(st);
            if (regime is G.Chop or G.Unavailable or G.Exhausted) continue;
            var atm = (int)(Math.Round(prev[^1].Close / 100, MidpointRounding.AwayFromZero) * 100);
            foreach (var w in new[] { -1, 1 })
            {
                var k = atm - (regime == G.Directional ? 100 * w : 0);
                if (!q.TryGetValue(k * w, out var qs)) continue;
                Bar b = qs[r - 1], old = qs[r - 11]; if (b.o <= 0 || b.v < 100 || b.oi is > 0 and < 100) continue;
                var window = OptionPremiumResponsePolicy.Prepare("sensex", w == 1 ? InstrumentType.CallOption : InstrumentType.PutOption, prev, 60, Time(r));
                if (window != null && old.v > 0 && b.c - old.c < window.RequiredGain) continue;
                if (qs[r].o <= 0) continue;
                var low = Sim(r, w, 0, qs, 0, 0); var high = Sim(r, w, 1, qs, 0, 0);
                if (low.x == 0 || high.x == 0) continue;
                lines.AppendLine(FormattableString.Invariant($"{day},{r},{w},{k},{(int)regime},{(int)st.State},{st.DirectionalEfficiency:F4},{low.entry},{low.x},{low.ex},{low.net},{low.fee},{high.x},{high.ex},{high.net},{high.fee}"));
                for (int kind = 1; kind <= 2; kind++)
                {
                    var u = Sim(r, w, 0, qs, kind, 0);
                    if (u.x == 0) continue;
                    var v = Sim(r, w, 1, qs, kind, 0);
                    if (v.x == 0) continue;
                    orders.AppendLine(FormattableString.Invariant($"{day},{r},{w},{k},{kind},{u.net},{v.net},{u.x},{u.ex},{u.fee},{v.x},{v.ex},{v.fee}"));
                }
            }
        }
        orderchunks.Add(orders.ToString());
        chunks.Add(lines.ToString());
    }
    Interlocked.Increment(ref count);
});
File.WriteAllText("oldpanel.csv", "d,r,w,k,regime,state,eff,entry,x0,e0,n0,f0,x1,e1,n1,f1\n" + string.Concat(chunks));
File.WriteAllText("oldorders.csv", "d,r,w,k,kind,n0,n1,x0,e0,f0,x1,e1,f1\n" + string.Concat(orderchunks));
Console.WriteLine(count);
record struct Result(int x, string ex, decimal entry, decimal gross, decimal fee, decimal net);
record struct Bar(decimal o, decimal h, decimal l, decimal c, decimal v, decimal oi);
