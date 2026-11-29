namespace TradingSystem.Application.Research.Swing;

public sealed record SwingDay(DateOnly Date, decimal Open, decimal High, decimal Low,
    decimal Close, long Volume = 0, decimal OpenInterest = 0);
public sealed record SwingContract(string Key, string Market, string Exchange, string Right,
    decimal Strike, DateOnly Expiry, int LotSize);
public sealed record SwingContractSnapshot(SwingContract Contract, SwingDay Day);
public sealed record SwingSignal(string Market, DateOnly Date, string Right, string Setup,
    decimal Spot, decimal Ema20, decimal Atr14, decimal Invalidation, decimal? NearbyBarrier);
public sealed record SwingCandidate(SwingContract Contract, decimal LastPremium, long PriorVolume,
    decimal OpenInterest, int DaysToExpiry, decimal PremiumCapital, decimal UnderlyingRisk,
    decimal? RoomToRisk, string Status, SwingPremiumScenario? PremiumScenario, SwingEntryPlan? EntryPlan = null);
public sealed record SwingScan(string Version, string Market, DateOnly AsOf, string Status,
    SwingSignal? Signal, IReadOnlyList<SwingCandidate> Candidates, IReadOnlyList<string> Reasons,
    string HourlyContext = "Unavailable");

// Advisory only. No orders, intraday policy, arming state, positions or services are referenced.
// Callers supply completed provider-native daily bars and as-of contract snapshots.
public static class SwingOpportunityScanner
{
    public const string Version = "swing-opportunity-v2-price-bounded";
    public static readonly IReadOnlyList<string> Markets = Array.AsReadOnly(new[] { "NIFTY", "BANKNIFTY", "SENSEX" });

    public static SwingScan Scan(string market, DateOnly asOf, IReadOnlyList<SwingDay> history,
        IReadOnlyList<SwingContractSnapshot> snapshots, IReadOnlyList<SwingPriceBar>? hourly = null)
    {
        if (!Markets.Contains(market)) throw new ArgumentException("Unsupported market.");
        if (history.Count > 10000 || snapshots.Count > 5000 || hourly?.Count > 10000) throw new ArgumentException("Scan input limit exceeded.");
        var bars = history.Where(b => b.Date <= asOf).OrderBy(b => b.Date).ToArray();
        Validate(bars);
        SwingScan Empty(string status, params string[] why) => new(Version, market, asOf, status, null, [], why);
        if (bars.Length < 21) return Empty("WarmingUp", "At least 21 completed daily observations are required.");
        if (bars[^1].Date != asOf) return Empty("Stale", "The requested completed session is missing.");
        var i = bars.Length - 1;
        var ema = new decimal[bars.Length];
        ema[0] = bars[0].Close;
        for (var j = 1; j < bars.Length; j++) ema[j] = ema[j - 1] + 2m / 21m * (bars[j].Close - ema[j - 1]);
        var last = bars[i];
        var ten = bars.Skip(i - 10).Take(10).ToArray();
        var five = bars.Skip(i - 5).Take(5).ToArray();
        var atr = bars.Skip(i - 13).Select((b, offset) => Math.Max(b.High - b.Low,
            Math.Max(Math.Abs(b.High - bars[i - 14 + offset].Close), Math.Abs(b.Low - bars[i - 14 + offset].Close)))).Average();
        SwingSignal? signal = null;
        foreach (var right in new[] { "CE", "PE" })
        {
            var call = right == "CE";
            var breakout = call ? last.Close > ten.Max(b => b.High) : last.Close < ten.Min(b => b.Low);
            var reversal = call
                ? last.Close > ema[i] && bars[i - 1].Close <= ema[i - 1] && last.Close > five.Max(b => b.High)
                : last.Close < ema[i] && bars[i - 1].Close >= ema[i - 1] && last.Close < five.Min(b => b.Low);
            var aligned = call ? last.Close > ema[i] && ema[i] > ema[i - 3] : last.Close < ema[i] && ema[i] < ema[i - 3];
            var counter = five.Zip(five.Skip(1)).Any(p => call ? p.Second.Close < p.First.Close : p.Second.Close > p.First.Close);
            var reclaim = call ? last.Close > bars[i - 1].High : last.Close < bars[i - 1].Low;
            if (!(breakout || reversal || aligned && counter && reclaim)) continue;
            var boundary = call ? five.Min(b => b.Low) : five.Max(b => b.High);
            var levels = bars.Skip(Math.Max(0, i - 20)).Take(Math.Min(i, 20));
            decimal? barrier = call ? levels.Where(b => b.High > last.Close).Select(b => (decimal?)b.High).Min()
                : levels.Where(b => b.Low < last.Close).Select(b => (decimal?)b.Low).Max();
            signal = new(market, asOf, right, reversal ? "BaseRecovery" : breakout ? "RangeEscape" : "PullbackContinuation",
                last.Close, ema[i], atr, boundary, barrier);
            break;
        }
        if (signal is null) return Empty("NoSetup", "No completed daily recovery, continuation or range escape.");
        var reasons = new List<string>();
        var candidates = new List<SwingCandidate>();
        foreach (var snapshot in snapshots.OrderBy(s => s.Contract.Key, StringComparer.Ordinal))
        {
            var c = snapshot.Contract;
            if (c.Market != market || c.Right != signal.Right) continue;
            ValidateContract(c);
            Validate([snapshot.Day]);
            var dte = c.Expiry.DayNumber - asOf.DayNumber;
            string? reject = snapshot.Day.Date != asOf ? "Missing or stale as-of premium" :
                dte is < 14 or > 120 ? "Outside 14–120 calendar-day horizon" :
                Math.Abs(c.Strike / signal.Spot - 1m) > .025m ? "Strike more than 2.5% from spot" :
                snapshot.Day.Volume < 50L * c.LotSize ? "Prior-session volume below 50 lots" :
                snapshot.Day.OpenInterest < 10L * c.LotSize ? "Prior-session OI below 10 lots" : null;
            if (reject is not null) { reasons.Add(c.Key + ": " + reject); continue; }
            var risk = Math.Abs(signal.Spot - signal.Invalidation);
            var room = signal.NearbyBarrier is { } level ? Math.Abs(level - signal.Spot) : (decimal?)null;
            candidates.Add(new(c, snapshot.Day.Close, snapshot.Day.Volume, snapshot.Day.OpenInterest, dte,
                snapshot.Day.Close * c.LotSize, risk, risk > 0 && room is not null ? room / risk : null,
                "WatchOnly: verify current executable depth before any separate trading approval",
                SwingPremiumScenario.Calculate(signal.Spot, c.Strike, snapshot.Day.Close, dte, c.Right == "CE"),
                SwingEntryAdmission.PlanFor(market)));
        }
        if (snapshots.GroupBy(s => s.Contract.Key).Any(g => g.Count() > 1)) throw new ArgumentException("Duplicate contract snapshot.");
        var ranked = candidates.OrderBy(c => Math.Abs(c.Contract.Strike - signal.Spot))
            .ThenBy(c => Math.Abs(c.DaysToExpiry - 45)).ThenByDescending(c => c.PriorVolume)
            .ThenBy(c => c.Contract.Key, StringComparer.Ordinal).ToArray();
        reasons.Add("OI is participation evidence, not proof of directional buying. No automatic order permission.");
        var cutoff = new DateTimeOffset(asOf.ToDateTime(new TimeOnly(15, 30)), TimeSpan.FromHours(5.5));
        var hours = (hourly ?? []).Where(b => b.IntervalMinutes == 60 && b.At.AddHours(1) <= cutoff &&
            b.At.ToOffset(TimeSpan.FromHours(5.5)).TimeOfDay >= new TimeSpan(9, 15, 0) &&
            b.At.ToOffset(TimeSpan.FromHours(5.5)).TimeOfDay <= new TimeSpan(14, 30, 0)).OrderBy(b => b.At).TakeLast(20).ToArray();
        if (hours.Select(b => b.At).Distinct().Count() != hours.Length || hours.Any(b => b.Open <= 0 || b.Close <= 0 || b.Low <= 0 ||
            b.High < Math.Max(b.Open, b.Close) || b.Low > Math.Min(b.Open, b.Close))) throw new ArgumentException("Invalid hourly context.");
        var context = "Unavailable";
        if (hours.Length >= 10 && DateOnly.FromDateTime(hours[^1].At.ToOffset(TimeSpan.FromHours(5.5)).DateTime) == asOf)
        {
            var mean = hours.TakeLast(10).Average(b => b.Close);
            var change = hours[^1].Close - hours[^4].Close;
            context = signal.Right == "CE" ? hours[^1].Close > mean && change > 0 ? "Aligned" : "NotAligned"
                : hours[^1].Close < mean && change < 0 ? "Aligned" : "NotAligned";
        }
        return new(Version, market, asOf, ranked.Length == 0 ? "NoEligibleContract" : "Watchlist", signal, ranked, reasons, context);
    }

    public static void Validate(IEnumerable<SwingDay> source)
    {
        var days = source.ToArray();
        if (days.Select(b => b.Date).Distinct().Count() != days.Length || days.Any(b =>
            b.Open <= 0 || b.Close <= 0 || b.Low <= 0 || b.High < Math.Max(b.Open, b.Close) ||
            b.Low > Math.Min(b.Open, b.Close) || b.Volume < 0 || b.OpenInterest < 0))
            throw new ArgumentException("Invalid or duplicate daily observations.");
    }

    public static void ValidateContract(SwingContract c)
    {
        if (!Markets.Contains(c.Market) || c.Exchange != (c.Market == "SENSEX" ? "BSE" : "NSE") ||
            c.Right is not ("CE" or "PE") || c.Strike <= 0 || c.LotSize <= 0 || string.IsNullOrWhiteSpace(c.Key))
            throw new ArgumentException("Invalid contract identity.");
    }
}
