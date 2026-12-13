namespace TradingSystem.Application.Research.Swing;

// Automatic swing discovery. Compare both directions on completed sessions only.
public static class SwingMultiplierPolicy
{
    public static SwingSignal? Detect(string market, IReadOnlyList<SwingDay> days)
    {
        SwingOpportunityScanner.Validate(days);
        if (days.Count < 21) return null;
        var ema = days[0].Close;
        var prior = ema;
        var atr = 0m;
        for (int i = 1; i < days.Count; i++)
        {
            var day = days[i];
            var previous = days[i - 1];
            if (previous.Date >= day.Date) throw new ArgumentException("Swing sessions must be chronological.");
            ema += 2m / 21m * (day.Close - ema);
            if (i == days.Count - 4) prior = ema;
            if (i >= days.Count - 14)
                atr += Math.Max(day.High, previous.Close) - Math.Min(day.Low, previous.Close);
        }
        atr /= 14;
        var last = days[^1];
        if (atr <= 0 || last.High == last.Low) return null;
        var history = days.Skip(days.Count - 21).Take(20).ToArray();
        SwingSignal? found = null;
        foreach (var call in new[] { true, false })
        {
            // Mirror a resistance rejection into a support test for puts.
            var sign = call ? 1 : -1;
            decimal Low(SwingDay d) => call ? d.Low : -d.High;
            decimal High(SwingDay d) => call ? d.High : -d.Low;
            var close = sign * last.Close;
            var trending = sign * (ema - prior) > 0 && close > sign * ema;
            var level = history.TakeLast(trending ? 5 : 20).Min(Low);
            var tests = history.Where(b => Low(b) <= level + .35m * atr && sign * b.Close >= Low(b) + .25m * atr).ToArray();
            if (tests.Length == 0 || Low(last) > level + .4m * atr || close < level + .1m * atr ||
                close > level + 1.5m * atr || close - Low(last) < .55m * (last.High - last.Low)) continue;
            var room = Math.Min(3 * atr, history.Max(High) - close);
            if (room <= 0) continue;
            if (found is not null) return null;
            var repeated = Array.IndexOf(history, tests[^1]) - Array.IndexOf(history, tests[0]) >= 2;
            var setup = (repeated ? "Repeated" : "") + (call ? "SupportReclaim" : "ResistanceRejection");
            found = new(market, last.Date, call ? "CE" : "PE", setup, last.Close, ema, atr,
                sign * Math.Min(level, Low(last)), last.Close + sign * room);
        }
        return found;
    }

    private static bool Eligible(SwingSignal s, SwingContract c) =>
        c.Market == s.Market && c.Right == s.Right && c.Expiry.DayNumber - s.Date.DayNumber is >= 7 and <= 45 &&
        Math.Abs(c.Strike - s.Spot) <= .025m * s.Spot;

    // Take a strike from every expiry before taking the second strike from any expiry.
    public static SwingContract[] Universe(SwingSignal signal, IEnumerable<SwingContract> contracts)
    {
        var centre = signal.Spot + (signal.Right == "CE" ? .5m : -.5m) * signal.Atr14;
        return contracts.Where(c => Eligible(signal, c)).GroupBy(c => c.Expiry)
            .SelectMany(g => g.OrderBy(c => Math.Abs(c.Strike - centre)).ThenBy(c => c.Strike)
                .ThenBy(c => c.Key, StringComparer.Ordinal).Select((contract, rank) => (contract, rank)))
            .OrderBy(x => x.rank).ThenBy(x => x.contract.Expiry).Select(x => x.contract).ToArray();
    }

    public static SwingEntryPlan Plan(string market) => new(1, .02m, new(9, 45),
        "Next session 09:20–09:45 IST only. The index must hold the tested level. No bid for an extended premium.",
        market == "BANKNIFTY");

    public static SwingScannerRow[] Rank(SwingSignal signal, IEnumerable<SwingContractSnapshot> snapshots)
    {
        var ranked = new List<(decimal Move, long Volume, SwingScannerRow Row)>();
        if (signal.NearbyBarrier is not { } bound) return [];
        var distance = Math.Abs(bound - signal.Spot);
        // Retain at least half of the rebound on Nifty and Sensex. Bank uses
        // the tested level itself, without moving its original decision stop.
        var boundary = signal.Market == "BANKNIFTY" ? signal.Invalidation :
            (signal.Spot + signal.Invalidation) / 2m;
        foreach (var (contract, day) in snapshots)
        {
            if (!Eligible(signal, contract) || day.Date != signal.Date) continue;
            SwingOpportunityScanner.ValidateContract(contract);
            SwingOpportunityScanner.Validate([day]);
            var price = day.Close;
            if (day.Volume < 50L * contract.LotSize || day.OpenInterest < 10L * contract.LotSize ||
                day.High <= day.Low || price > day.Low + .85m * (day.High - day.Low) || price < .15m * signal.Atr14) continue;
            var scenario = SwingPremiumScenario.Calculate(signal.Spot, contract.Strike, price,
                contract.Expiry.DayNumber - signal.Date.DayNumber, signal.Right == "CE");
            if (scenario?.SpotForDouble is not { } target) continue;
            var move = (target - signal.Spot) * (signal.Right == "CE" ? 1 : -1);
            if (move <= 0 || move > distance) continue;
            ranked.Add((move, day.Volume, new(contract.Key, contract.Right, contract.Strike,
                contract.Expiry, contract.LotSize, price, price * .7m, price * 2, price * contract.LotSize,
                "Pending review", Plan(signal.Market))
            {
                SpotForDouble = target, EntryBoundary = boundary,
                SignalSpot = signal.Spot, DailyRange = signal.Atr14
            }));
        }
        return ranked.OrderBy(x => x.Move).ThenByDescending(x => x.Volume).ThenBy(x => x.Row.Strike)
            .ThenBy(x => x.Row.Expiry).ThenBy(x => x.Row.Contract, StringComparer.Ordinal).Select(x => x.Row).ToArray();
    }
}
