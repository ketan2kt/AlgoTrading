using TradingSystem.Application.Execution;

namespace TradingSystem.Application.Research.Swing;

public sealed record SwingPriceBar(DateTimeOffset At, decimal Open, decimal High, decimal Low,
    decimal Close, long Volume, int IntervalMinutes);
public sealed record SwingHistory(SwingContract Contract, IReadOnlyList<SwingDay> Days, IReadOnlyList<SwingPriceBar> Prices);
public enum SwingEntryTiming { PriceBounded, ImmediateBenchmark }
public sealed record SwingReplayOptions(decimal TargetMultiple = 2m, decimal StopFraction = .30m,
    decimal Friction = .005m, int MaximumSessions = 15, int EntryDelayMinutes = 0,
    SwingEntryTiming EntryTiming = SwingEntryTiming.PriceBounded);
public sealed record SwingReplayTrade(string Market, string Contract, DateOnly SignalDate, string Setup,
    DateTimeOffset Entered, DateTimeOffset? Exited, decimal Entry, decimal? Exit, int Quantity,
    string Outcome, decimal? Net, decimal? Costs, decimal Capital, int DailyFallbackSessions,
    decimal? MarkedNet, IReadOnlyList<string> Evidence, DateOnly? ReservedThrough = null, SwingEntryReceipt? EntryReceipt = null);
public sealed record SwingReplayReport(string Version, SwingReplayOptions Options, IReadOnlyList<SwingScan> Scans,
    IReadOnlyList<SwingReplayTrade> Trades, IReadOnlyList<string> Skipped, decimal ClosedNet,
    decimal ClosedEquityDrawdown, decimal PeakPremiumCapital, string EvidenceClass);

public static class SwingOpportunityReplay
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    public static SwingReplayReport Run(IReadOnlyDictionary<string, IReadOnlyList<SwingDay>> markets,
        IReadOnlyList<SwingHistory> contracts, SwingReplayOptions options,
        IReadOnlyDictionary<string, IReadOnlyList<SwingPriceBar>>? hourly = null)
    {
        if (options.TargetMultiple <= 1 || options.StopFraction is <= 0 or >= 1 || options.Friction is < 0 or > .05m ||
            options.MaximumSessions is < 1 or > 60 || options.EntryDelayMinutes is < 0 or > 60 || !Enum.IsDefined(options.EntryTiming))
            throw new ArgumentException("Invalid swing replay parameters.");
        if (contracts.Select(c => c.Contract.Key).Distinct().Count() != contracts.Count) throw new ArgumentException("Duplicate history identity.");
        foreach (var h in contracts)
        {
            SwingOpportunityScanner.ValidateContract(h.Contract);
            SwingOpportunityScanner.Validate(h.Days);
            if (h.Prices.Select(b => b.At).Distinct().Count() != h.Prices.Count || h.Prices.Any(b => b.IntervalMinutes is < 1 or > 60 ||
                b.Open <= 0 || b.Close <= 0 || b.Low <= 0 || b.High < Math.Max(b.Open, b.Close) || b.Low > Math.Min(b.Open, b.Close) || b.Volume < 0))
                throw new ArgumentException("Invalid or duplicate option path.");
        }
        var scans = new List<SwingScan>(); var trades = new List<SwingReplayTrade>(); var skipped = new List<string>();
        foreach (var (market, source) in markets.OrderBy(x => x.Key))
        {
            SwingOpportunityScanner.Validate(source);
            var days = source.OrderBy(b => b.Date).ToArray();
            DateOnly? occupiedThrough = null;
            for (var i = 0; i < days.Length; i++)
            {
                var date = days[i].Date;
                var snapshots = contracts.Where(c => c.Contract.Market == market).Select(h =>
                    (h.Contract, Day: h.Days.LastOrDefault(b => b.Date == date)))
                    .Where(x => x.Day is not null).Select(x => new SwingContractSnapshot(x.Contract, x.Day!)).ToArray();
                var scan = SwingOpportunityScanner.Scan(market, date, days, snapshots,
                    hourly is not null && hourly.TryGetValue(market, out var hours) ? hours : null);
                scans.Add(scan);
                if (scan.Signal is null) continue;
                if (i == days.Length - 1) { skipped.Add($"{market} {date}: next session unavailable; watchlist only"); continue; }
                if (occupiedThrough >= days[i + 1].Date) { skipped.Add($"{market} {date}: existing swing position; no stacking"); continue; }
                if (scan.Candidates.Count == 0) { skipped.Add($"{market} {date}: no eligible as-of contract in supplied universe"); continue; }
                var selected = scan.Candidates[0];
                var history = contracts.Single(h => h.Contract.Key == selected.Contract.Key);
                var trade = Walk(scan.Signal, history, days.Skip(i + 1).ToArray(), options);
                trades.Add(trade);
                // An uncertain open position remains occupied. Do not invent a replacement entry after missing data.
                if (trade.Capital > 0) occupiedThrough = trade.Exited is { } exit
                    ? DateOnly.FromDateTime(exit.ToOffset(Ist).DateTime) : days[^1].Date;
                else if (trade.ReservedThrough is { } reserved) occupiedThrough = reserved;
            }
        }
        decimal equity = 0, peak = 0, drawdown = 0;
        foreach (var t in trades.Where(t => t.Net is not null).OrderBy(t => t.Exited))
        { equity += t.Net!.Value; peak = Math.Max(peak, equity); drawdown = Math.Max(drawdown, peak - equity); }
        var events = trades.Where(t => t.Capital > 0).Select(t => (At: t.Entered, Delta: t.Capital))
            .Concat(trades.Where(t => t.Exited is not null).Select(t => (At: t.Exited!.Value, Delta: -t.Capital)))
            .OrderBy(x => x.At).ThenByDescending(x => x.Delta);
        decimal capital = 0, maximum = 0;
        foreach (var e in events) { capital += e.Delta; maximum = Math.Max(maximum, capital); }
        return new(SwingOpportunityScanner.Version, options, scans, trades, skipped, equity, drawdown, maximum,
            "Candle-modeled, not executable-depth verified. Open, missing and ambiguous outcomes excluded from closed net.");
    }

    private static SwingReplayTrade Walk(SwingSignal signal, SwingHistory h, SwingDay[] sessions, SwingReplayOptions o)
    {
        var first = sessions[0].Date; var c = h.Contract; var quantity = c.LotSize;
        var entryTime = new TimeSpan(9, 15, 0).Add(TimeSpan.FromMinutes(o.EntryDelayMinutes));
        var warnings = new List<string>(); var fallback = 0;
        var byDate = h.Prices.Where(b => b.At.ToOffset(Ist).TimeOfDay >= new TimeSpan(9, 15, 0) &&
            b.At.ToOffset(Ist).TimeOfDay < new TimeSpan(15, 30, 0))
            .GroupBy(b => DateOnly.FromDateTime(b.At.ToOffset(Ist).DateTime)).ToDictionary(g => g.Key, g => g.OrderBy(b => b.At).ToArray());
        SwingPriceBar[] Path(DateOnly day)
        {
            if (byDate.TryGetValue(day, out var intraday) && intraday.Any(b => b.Volume > 0)) return intraday;
            var daily = h.Days.SingleOrDefault(b => b.Date == day);
            if (daily is null || daily.Volume == 0) return [];
            fallback++;
            return [new(new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 15)), Ist), daily.Open, daily.High, daily.Low, daily.Close, daily.Volume, 375)];
        }
        var firstPath = Path(first);
        SwingEntryReceipt? receipt = null;
        decimal? decisionFloor = null;
        SwingPriceBar? opening = null;
        var plan = o.EntryTiming == SwingEntryTiming.PriceBounded ? SwingEntryAdmission.PlanFor(c.Market) : null;
        if (plan is not null)
        {
            // A price wait is not permission to weaken the existing timely-entry liquidity check.
            var decisionQuote = firstPath.FirstOrDefault(b => b.Volume > 0 && b.IntervalMinutes <= 5 &&
                b.At.ToOffset(Ist).TimeOfDay >= entryTime && b.At.ToOffset(Ist).TimeOfDay <= entryTime.Add(TimeSpan.FromMinutes(30)));
            if (decisionQuote is null)
                return NoEntry("EntryUnavailable", null, "No timely traded quote at the requested decision window; do not open a pending plan.");
            if (plan.PreserveDecisionStop) decisionFloor = decisionQuote.Open * (1 + o.Friction) * (1 - o.StopFraction);
            var reference = firstPath.FirstOrDefault(b => b.Volume > 0 && b.IntervalMinutes <= 5 &&
                b.At.ToOffset(Ist).TimeOfDay <= new TimeSpan(9, 45, 0));
            if (reference is null) warnings.Add("No timely five-minute-or-finer reference; price-bounded entry cannot be established.");
            else
            {
                var pendingCount = Math.Min(plan.MaximumPendingSessions, sessions.Length);
                for (var pending = 0; pending < pendingCount; pending++)
                {
                    var date = sessions[pending].Date;
                    if (date >= c.Expiry || pending > 0 && SwingEntryAdmission.Invalidated(signal, sessions[pending - 1].Close))
                        return NoEntry("SetupInvalidated", date, "Pending entry cancelled before purchase; expiry or completed daily invalidation.");
                    var path = pending == 0 ? firstPath : Path(date);
                    var observations = path.Where(b => b.Volume > 0 && b.IntervalMinutes <= 5 && b.At >= decisionQuote.At &&
                        b.At.ToOffset(Ist).TimeOfDay >= (pending == 0 ? entryTime : new TimeSpan(9, 15, 0)) &&
                        b.At.ToOffset(Ist).TimeOfDay <= plan.LastEntryTime.ToTimeSpan()).ToArray();
                    foreach (var observation in observations)
                    {
                        if (decisionFloor is { } floor && (observation.Open <= floor || path.Any(b => b.Volume > 0 &&
                            b.At >= decisionQuote.At && b.At.AddMinutes(b.IntervalMinutes) <= observation.At && b.Low <= floor)))
                            return NoEntry("SetupInvalidated", date, "Bank Nifty pending plan breached its original decision stop before entry.");
                        if (!SwingEntryAdmission.Allows(plan, reference.Open, observation.Open)) continue;
                        opening = observation;
                        break;
                    }
                    if (opening is null)
                    {
                        if (decisionFloor is { } endFloor && path.Any(b => b.Volume > 0 && b.At >= decisionQuote.At && b.Low <= endFloor))
                            return NoEntry("SetupInvalidated", date, "Completed pending session breached the original Bank Nifty decision stop.");
                        continue;
                    }
                    receipt = new(reference.At, reference.Open, SwingEntryAdmission.MaximumQuotedPremium(plan, reference.Open), pending + 1, decisionFloor);
                    warnings.Add("Price-bounded swing entry; first observed affordable candle open, never a hindsight candle-low fill. Daily invalidation uses completed closes only.");
                    sessions = sessions.Skip(pending).ToArray();
                    firstPath = path;
                    break;
                }
                if (opening is null) return NoEntry(pendingCount == plan.MaximumPendingSessions ? "PendingExpired" : "Pending",
                    sessions[pendingCount - 1].Date, "No affordable observed entry while the original contract was reserved; no substitute or reset reference.");
            }
        }
        else opening = firstPath.FirstOrDefault(b => b.Volume > 0 && b.At.ToOffset(Ist).TimeOfDay >= entryTime &&
            b.At.ToOffset(Ist).TimeOfDay <= entryTime.Add(TimeSpan.FromMinutes(30)));

        SwingReplayTrade NoEntry(string outcome, DateOnly? reserved, string reason) => new(c.Market, c.Key, signal.Date, signal.Setup,
            new(first.ToDateTime(new TimeOnly(9, 15)), Ist), null, 0, null, quantity, outcome, null, null, 0, fallback, null,
            warnings.Append(reason).ToArray(), reserved);
        if (opening is null || first >= c.Expiry)
            return NoEntry("EntryUnavailable", null, "No timely traded reference or entry candle.");
        decimal entry = opening.Open * (1 + o.Friction), stop = entry * (1 - o.StopFraction), target = entry * o.TargetMultiple;
        if (decisionFloor is { } protectedFloor) stop = Math.Max(stop, protectedFloor);
        var entered = opening.At; decimal mark = entry; DateTimeOffset markedAt = entered;
        SwingReplayTrade Result(string outcome, decimal? exit, DateTimeOffset? at, bool closed, bool canMark = true)
        {
            decimal? costs = exit is { } p ? Cost(entry, p, quantity, c.Exchange) : null;
            decimal? net = closed && exit is { } fill ? (fill - entry) * quantity - costs : null;
            var marked = canMark ? (mark * (1 - o.Friction) - entry) * quantity - Cost(entry, mark * (1 - o.Friction), quantity, c.Exchange) : (decimal?)null;
            return new(c.Market, c.Key, signal.Date, signal.Setup, entered, at, entry, exit, quantity, outcome, net, costs,
                entry * quantity, fallback, closed ? null : marked, warnings.ToArray(), null, receipt);
        }
        for (var dayIndex = 0; dayIndex < Math.Min(o.MaximumSessions, sessions.Length); dayIndex++)
        {
            var day = sessions[dayIndex].Date;
            if (day >= c.Expiry) { warnings.Add("Expiry boundary reached without a verified preceding exit."); return Result("UnsupportedExpiry", null, null, false, false); }
            var path = dayIndex == 0 ? firstPath : Path(day);
            if (!path.Any(b => b.Volume > 0)) { warnings.Add($"Missing option session {day}; path stops here."); return Result("MissingSession", null, null, false, false); }
            foreach (var b in path.Where(b => b.At >= entered && b.Volume > 0))
            {
                mark = b.Close; markedAt = b.At;
                if (b.Open <= stop) return Result("GapStop", b.Open * (1 - o.Friction), b.At, true);
                if (b.Open >= target) return Result("Target", target * (1 - o.Friction), b.At, true);
                if (b.Low <= stop && b.High >= target)
                { warnings.Add("Stop and target share an OHLC candle; order unknown."); return Result("Ambiguous", null, null, false, false); }
                if (b.Low <= stop) return Result("Stop", stop * (1 - o.Friction), b.At, true);
                if (b.High >= target) return Result("Target", target * (1 - o.Friction), b.At, true);
            }
            if (dayIndex == o.MaximumSessions - 1)
            {
                var last = path.Last(b => b.Volume > 0);
                if (last.At.AddMinutes(last.IntervalMinutes).ToOffset(Ist).TimeOfDay < new TimeSpan(15, 25, 0))
                { warnings.Add("No close-window observation for the scheduled exit."); return Result("MissingTimeExit", null, null, false, false); }
                return Result("TimeExit", mark * (1 - o.Friction), markedAt, true);
            }
        }
        warnings.Add("End of supplied history; unrealized liquidation estimate is separate from closed net.");
        return Result("Open", null, null, false);
    }

    private static decimal Cost(decimal entry, decimal exit, int quantity, string exchange) =>
        PaperTradingCostModel.CalculateOptionCharges([new(PaperOptionTransactionSide.Buy, entry, quantity),
            new(PaperOptionTransactionSide.Sell, exit, quantity)], exchange).Total;
}
