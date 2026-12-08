using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

// Offline price-action evidence, NOT an option-P&L or production-policy replay.
// Existing completed-break and retest functions are reused, not tuned here.
internal static class LongHistorySetupStudy
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly TimeSpan India = TimeSpan.FromHours(5.5);
    private static readonly int[] Horizons = [15, 30, 60];
    private static readonly int[] EntryDelays = [0, 1];
    private static readonly Func<IReadOnlyList<StrategyPriceBar>, Direction, bool> AcceptedBreak =
        typeof(SharedMarketContextPolicy).GetMethod("AcceptedBreak", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<IReadOnlyList<StrategyPriceBar>, Direction, bool>>();
    internal sealed record Signal(string Family, Direction Direction, int Index, decimal Invalidation,
        decimal Atr, decimal PreTriggerEma, bool Aligned, decimal Efficiency, decimal Flips);
    internal sealed record Trade(string Date, string Period, string Regime, string Family,
        Direction Direction, DateTimeOffset SignalAt, DateTimeOffset EntryAt, DateTimeOffset ExitAt,
        decimal Entry, decimal Invalidation, decimal Risk, decimal GrossR, string ExitReason,
        bool Aligned, bool WithinBudget, decimal Efficiency, decimal Flips);

    internal static Signal[] Discover(IReadOnlyList<StrategyPriceBar> bars, bool includeExistingEarly = false, string market = "nifty")
    {
        var result = new List<Signal>();
        var prefix = new List<StrategyPriceBar>();
        var active = new Dictionary<Direction, bool> { [Direction.Buy] = false, [Direction.Sell] = false };
        var retests = new HashSet<(Direction, DateTimeOffset)>();
        Direction? previousEarly = null;
        for (var i = 0; i < bars.Count - 1; i++)
        {
            if (i > 0 && bars[i].OpenTimeUtc - bars[i - 1].OpenTimeUtc != TimeSpan.FromMinutes(1))
            {
                prefix.Clear();
                active[Direction.Buy] = active[Direction.Sell] = false;
                previousEarly = null;
            }
            prefix.Add(bars[i]);
            var minimum = includeExistingEarly ? (market == "nifty" ? 15 : 12) : 23;
            if (prefix.Count < minimum || bars[i + 1].OpenTimeUtc - bars[i].OpenTimeUtc != TimeSpan.FromMinutes(1)) continue;
            var prior = prefix.SkipLast(1).TakeLast(15).ToArray();
            var atr = Atr(prior);
            if (atr <= 0m) continue;
            var before = prefix.SkipLast(1).Select(b => b.Close).ToArray();
            var fast = TechnicalIndicators.ExponentialMovingAverage(before, Math.Min(9, before.Length));
            var slow = TechnicalIndicators.ExponentialMovingAverage(before, Math.Min(21, before.Length));
            var recent = prefix.TakeLast(20).ToArray();
            var changes = recent.Zip(recent.Skip(1), (a, b) => b.Close - a.Close).ToArray();
            var distance = changes.Sum(Math.Abs);
            var efficiency = distance == 0m ? 0m : Math.Abs(recent[^1].Close - recent[0].Close) / distance;
            var signs = changes.Where(v => v != 0m).Select(Math.Sign).ToArray();
            var flips = signs.Length < 2 ? 0m : (decimal)signs.Zip(signs.Skip(1)).Count(p => p.First != p.Second) / (signs.Length - 1);
            var previous = prefix[^2]; var latest = prefix[^1];
            var basis = prefix.SkipLast(2).TakeLast(20).ToArray();
            if (includeExistingEarly)
            {
                var early = market == "nifty" ? EarlyContinuationEntryPolicy.EvaluateNifty(prefix) : EarlyContinuationEntryPolicy.Evaluate(prefix);
                if (early.Direction is null && market != "nifty") early = EarlyContinuationEntryPolicy.EvaluateBodyReclaim(prefix);
                if (early.Direction is { } direction && direction != previousEarly)
                {
                    var sign = direction == Direction.Buy ? 1m : -1m;
                    result.Add(new("ExistingEarlyPullback", direction, i, early.Stop, atr, fast,
                        sign * (fast - slow) > 0m, efficiency, flips));
                }
                previousEarly = early.Direction;
            }
            foreach (var direction in new[] { Direction.Buy, Direction.Sell })
            {
                var sign = direction == Direction.Buy ? 1m : -1m;
                void Add(string family, decimal stop) => result.Add(new(family, direction, i, stop, atr, fast,
                    sign * (fast - slow) > 0m, efficiency, flips));
                var accepted = AcceptedBreak(prefix, direction);
                if (accepted && !active[direction])
                    Add("AcceptedBreak", direction == Direction.Buy ? prefix.TakeLast(5).Min(b => b.Low) : prefix.TakeLast(5).Max(b => b.High));
                active[direction] = accepted;
                if (sign * (latest.Close - latest.Open) > 0m)
                {
                    foreach (var pattern in CompletedLevelRetestPolicy.Find(prefix, direction, atr))
                        if (retests.Add((direction, pattern.ImpulseAtUtc))) { Add("BreakRetest", pattern.Stop); break; }
                }
                var level = direction == Direction.Buy ? basis.Min(b => b.Low) : basis.Max(b => b.High);
                var excursion = direction == Direction.Buy ? previous.Low < level : previous.High > level;
                if (excursion && sign * (previous.Close - level) >= 0m && sign * (latest.Close - level) > 0m &&
                    sign * (latest.Close - latest.Open) > 0m && sign * (latest.Close - previous.Close) > 0m)
                    Add("FailedBreakReclaim", direction == Direction.Buy ? previous.Low - .1m * atr : previous.High + .1m * atr);
            }
        }
        return result.ToArray();
    }

    internal static Trade? Label(string date, string regime, IReadOnlyList<StrategyPriceBar> bars,
        Signal signal, int horizon, int delay)
    {
        var entryIndex = signal.Index + 1 + delay;
        if (entryIndex >= bars.Count || bars[entryIndex].OpenTimeUtc - bars[signal.Index].OpenTimeUtc != TimeSpan.FromMinutes(1 + delay)) return null;
        var entry = bars[entryIndex].Open;
        var sign = signal.Direction == Direction.Buy ? 1m : -1m;
        var risk = sign * (entry - signal.Invalidation);
        if (risk <= 0m) return null;
        var target = entry + sign * 2m * risk;
        var last = Math.Min(bars.Count - 1, entryIndex + horizon - 1);
        for (var j = entryIndex; j <= last; j++)
        {
            if (j > entryIndex && bars[j].OpenTimeUtc - bars[j - 1].OpenTimeUtc != TimeSpan.FromMinutes(1)) return null;
            var bar = bars[j];
            decimal? exit = null; string reason = "";
            if (sign * (bar.Open - signal.Invalidation) <= 0m) { exit = bar.Open; reason = "StopGap"; }
            else if (signal.Direction == Direction.Buy ? bar.Low <= signal.Invalidation : bar.High >= signal.Invalidation)
            { exit = signal.Invalidation; reason = "StopFirst"; }
            else if (signal.Direction == Direction.Buy ? bar.High >= target : bar.Low <= target)
            { exit = target; reason = "Target2R"; }
            else if (j == last) { exit = bar.Close; reason = last - entryIndex + 1 < horizon ? "SessionClose" : "Horizon"; }
            if (exit is null) continue;
            return new(date, Period(date), regime, signal.Family, signal.Direction,
                bars[signal.Index].OpenTimeUtc.AddMinutes(1), bars[entryIndex].OpenTimeUtc, bar.OpenTimeUtc.AddMinutes(1),
                entry, signal.Invalidation, risk, sign * (exit.Value - entry) / risk, reason,
                signal.Aligned, Math.Abs(bars[signal.Index].Close - signal.PreTriggerEma) <= EarlyContinuationEntryPolicy.MaximumExtensionAtr * signal.Atr,
                signal.Efficiency, signal.Flips);
        }
        return null;
    }

    internal static bool KnownInvalidatedBeforeFill(IReadOnlyList<StrategyPriceBar> bars, Signal signal, int delay)
    {
        var index = signal.Index + 1 + delay;
        if (index >= bars.Count || bars[index].OpenTimeUtc - bars[signal.Index].OpenTimeUtc != TimeSpan.FromMinutes(1 + delay))
            return false; // Missing execution data is still unknown, never a free rejection.
        var sign = signal.Direction == Direction.Buy ? 1m : -1m;
        return sign * (bars[index].Open - signal.Invalidation) <= 0m;
    }

    internal static string Period(string date) => string.CompareOrdinal(date, "2026-01-01") < 0 ? "Development" :
        string.CompareOrdinal(date, "2026-07-01") < 0 ? "Validation" :
        string.CompareOrdinal(date, "2026-10-26") < 0 ? "HistoricalTest" : "PreviouslyExamined";

    internal static (Trade[] Trades, int Censored) SelectPortfolio(string date, string regime,
        IReadOnlyList<StrategyPriceBar> bars, IReadOnlyList<Signal> signals, string family,
        string cohort, int cap, int horizon, int delay)
    {
        var selected = new List<Trade>(); DateTimeOffset? busyUntil = null;
        foreach (var signal in signals.Where(s => s.Family == family && (cohort == "All" || s.Aligned) &&
            (cohort != "AlignedWithinBudget" || Math.Abs(bars[s.Index].Close - s.PreTriggerEma) <= EarlyContinuationEntryPolicy.MaximumExtensionAtr * s.Atr))
            .OrderBy(s => s.Index))
        {
            if (selected.Count >= cap) break;
            var entryIndex = signal.Index + 1 + delay;
            if (entryIndex >= bars.Count) break;
            var entryAt = bars[entryIndex].OpenTimeUtc;
            if (busyUntil is { } busy && entryAt < busy) continue;
            // This invalidation is known at the proposed entry OPEN, not from
            // a later outcome. Do not count an already invalid setup as a fill.
            var sign = signal.Direction == Direction.Buy ? 1m : -1m;
            if (sign * (bars[entryIndex].Open - signal.Invalidation) <= 0m) continue;
            var trade = Label(date, regime, bars, signal, horizon, delay);
            // Unknown inventory must not disappear so a later known winner
            // can take its place. Retain only the closed supported prefix.
            if (trade is null) return (selected.ToArray(), 1);
            selected.Add(trade); busyUntil = trade.ExitAt;
        }
        return (selected.ToArray(), 0);
    }

    private static string Regime(StrategyPriceBar[] bars)
    {
        var width = bars.Max(b => b.High) - bars.Min(b => b.Low);
        if (width <= 0m) return "Range";
        var net = bars[^1].Close - bars[0].Open;
        if (Math.Abs(net) / width >= .65m) return "Directional";
        var low = bars[0].Close; var high = low; var up = 0m; var down = 0m;
        foreach (var bar in bars)
        {
            up = Math.Max(up, bar.Close - low); down = Math.Max(down, high - bar.Close);
            low = Math.Min(low, bar.Close); high = Math.Max(high, bar.Close);
        }
        return up >= .5m * width && down >= .5m * width ? "TwoSidedReversal" : "RangeRotation";
    }

    private static decimal Atr(StrategyPriceBar[] bars) => bars.Skip(1).Select((b, i) =>
        Math.Max(b.High - b.Low, Math.Max(Math.Abs(b.High - bars[i].Close), Math.Abs(b.Low - bars[i].Close)))).Average();

    internal static void Run(string directory, string output, bool includeExistingEarly = false)
    {
        if (File.Exists(output)) throw new IOException("Refusing to overwrite long-history evidence.");
        var summaries = new List<object>(); var regimeSummaries = new List<object>(); var daily = new List<object>();
        var coverage = new List<object>(); var identities = new List<object>();
        var eventPath = Path.ChangeExtension(output, ".events.ndjson");
        using var events = new StreamWriter(new FileStream(eventPath, FileMode.CreateNew, FileAccess.Write));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var market in new[] { "nifty", "bank-nifty", "sensex" })
        {
            var all = new SortedDictionary<DateTimeOffset, StrategyPriceBar>();
            foreach (var file in Directory.GetFiles(Path.Combine(directory, market), "*.json").Where(p => !p.EndsWith(".receipt.json", StringComparison.Ordinal)).Order())
            {
                var bytes = File.ReadAllBytes(file); var hash = Convert.ToHexString(SHA256.HashData(bytes));
                using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.ChangeExtension(file, ".receipt.json")));
                if (!hash.Equals(receipt.RootElement.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Source checksum mismatch.");
                identities.Add(new { market, file = Path.GetFileName(file), sha256 = hash });
                using var source = JsonDocument.Parse(bytes);
                foreach (var row in source.RootElement.GetProperty("data").GetProperty("candles").EnumerateArray())
                {
                    var at = row[0].GetDateTimeOffset().ToOffset(India);
                    if (TimeOnly.FromDateTime(at.DateTime) < new TimeOnly(9, 15) || TimeOnly.FromDateTime(at.DateTime) >= new TimeOnly(15, 30)) continue;
                    var bar = new StrategyPriceBar(at, row[1].GetDecimal(), row[2].GetDecimal(), row[3].GetDecimal(), row[4].GetDecimal());
                    if (all.TryGetValue(at, out var old) && old != bar) throw new InvalidDataException("Conflicting duplicate price.");
                    all[at] = bar;
                }
            }
            var sessions = all.Values.GroupBy(b => b.OpenTimeUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .ToDictionary(g => g.Key, g => g.OrderBy(b => b.OpenTimeUtc).ToArray());
            var signals = sessions.ToDictionary(p => p.Key, p => Discover(p.Value, includeExistingEarly, market));
            var regimes = sessions.ToDictionary(p => p.Key, p => Regime(p.Value));
            coverage.Add(new { market, candles = all.Count, sessions = sessions.Count, signals = signals.Sum(p => p.Value.Length),
                completeSessions = sessions.Count(p => p.Value.Length == 375), first = sessions.Keys.Min(), last = sessions.Keys.Max() });
            foreach (var (date, found) in signals)
            {
                var bars = sessions[date];
                foreach (var signal in found)
                {
                    var index = signal.Index; var side = signal.Direction == Direction.Buy ? 1m : -1m;
                    var prefix = bars.Take(index + 1).ToArray();
                    var closes = bars.Take(index).Select(b => b.Close).ToArray();
                    var slow = TechnicalIndicators.ExponentialMovingAverage(closes, Math.Min(21, closes.Length));
                    var prior8 = bars.Take(index).TakeLast(8).ToArray();
                    var trigger = signal.Direction == Direction.Buy ? prior8.Max(b => b.High) : prior8.Min(b => b.Low);
                    var recent = bars.Take(index + 1).TakeLast(20).ToArray();
                    var width = recent.Max(b => b.High) - recent.Min(b => b.Low);
                    var level = MiddayChopConfirmationPolicy.ConfirmCompletedStructure(prefix, signal.Direction, 60);
                    var labels = Horizons.SelectMany(horizon => EntryDelays.Select(delay =>
                        new { horizon, delay, knownInvalidatedBeforeFill = KnownInvalidatedBeforeFill(bars, signal, delay),
                            trade = Label(date, regimes[date], bars, signal, horizon, delay) })).ToArray();
                    events.WriteLine(JsonSerializer.Serialize(new
                    {
                        market, date, period = Period(date), regime = regimes[date], signal,
                        signalAt = bars[index].OpenTimeUtc.AddMinutes(1),
                        features = new
                        {
                            aligned = signal.Aligned ? 1m : 0m, signal.Efficiency, signal.Flips,
                            emaSpreadAtr = side * (signal.PreTriggerEma - slow) / signal.Atr,
                            emaDistanceAtr = side * (bars[index].Close - signal.PreTriggerEma) / signal.Atr,
                            impulseBodyAtr = side * (bars[index].Close - bars[index].Open) / signal.Atr,
                            triggerExtensionAtr = side * (bars[index].Close - trigger) / signal.Atr,
                            progress3Atr = side * (bars[index].Close - bars[index - 3].Close) / signal.Atr,
                            recentRangeAtr = width / signal.Atr,
                            rangePosition = width <= 0m ? .5m : signal.Direction == Direction.Buy
                                ? (bars[index].Close - recent.Min(b => b.Low)) / width : (recent.Max(b => b.High) - bars[index].Close) / width,
                            structuralRiskAtr = side * (bars[index].Close - signal.Invalidation) / signal.Atr,
                            confirmedFive = level.Permitted ? 1m : 0m,
                            freshFive = level.Permitted && level.ConfirmedAtUtc == bars[index].OpenTimeUtc.AddMinutes(1) ? 1m : 0m
                        }, labels
                    }));
                }
            }
            foreach (var horizon in new[] { 15, 30, 60 }) foreach (var delay in new[] { 0, 1 })
            {
                foreach (var family in includeExistingEarly ? new[] { "AcceptedBreak", "BreakRetest", "FailedBreakReclaim", "ExistingEarlyPullback" } : new[] { "AcceptedBreak", "BreakRetest", "FailedBreakReclaim" })
                foreach (var cohort in new[] { "All", "Aligned", "AlignedWithinBudget" }) foreach (var cap in new[] { 3, int.MaxValue })
                {
                    var selected = new List<Trade>(); var unsupported = 0;
                    foreach (var (date, found) in signals)
                    {
                        var portfolio = SelectPortfolio(date, regimes[date], sessions[date], found, family, cohort, cap, horizon, delay);
                        selected.AddRange(portfolio.Trades); unsupported += portfolio.Censored;
                    }
                    foreach (var fee in new[] { 0m, .10m, .20m })
                    foreach (var period in new[] { "AllPeriods", "Development", "Validation", "HistoricalTest", "PreviouslyExamined" })
                    {
                        var trades = selected.Where(t => period == "AllPeriods" || t.Period == period).ToArray();
                        summaries.Add(new { market, family, cohort, horizon, delay, cap = cap == int.MaxValue ? "Unlimited" : "First3",
                            normalizedFrictionR = fee, period, censoredSessionPrefixes = unsupported, metrics = Metrics(trades, fee) });
                        if (horizon == 30 && delay == 0 && cap == 3 && fee == .10m)
                        {
                            foreach (var group in trades.GroupBy(t => t.Regime))
                                regimeSummaries.Add(new { market, family, cohort, period, regime = group.Key, metrics = Metrics(group.ToArray(), fee) });
                            if (period == "AllPeriods") foreach (var group in trades.GroupBy(t => t.Date))
                                daily.Add(new { market, family, cohort, date = group.Key, regime = group.First().Regime,
                                    metrics = Metrics(group.ToArray(), fee), trades = group.ToArray() });
                        }
                    }
                }
            }
            Console.WriteLine($"{market}: {all.Count} candles, {sessions.Count} sessions, {signals.Sum(p => p.Value.Length)} causal pattern events; {watch.Elapsed.TotalSeconds:F1}s.");
        }
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            scope = "Frozen, offline INDEX PRICE ACTION study. All results in structural-risk R, not rupees or option after-cost P&L. NOT production-policy replay. No strategy promotion or original-trade parity claimed.",
            protocol = "docs/long-history-entry-study-20261207.md", elapsedSeconds = watch.Elapsed.TotalSeconds,
            discoveryVariant = includeExistingEarly ? "Existing early/body-reclaim patterns; Nifty15/Bank12/Sensex12 completed-bar warmup. Not full production gates." : "Original three families with23-bar research warmup.",
            entry = "Next available minute OPEN, optionally one extra minute delayed; no future outcome selects a signal. One open position per market/family/cohort. No retrospective best-three selection.",
            outcomes = "Frozen structural stop, 2R target, 15/30/60 minutes or session end. Stop first if both barriers in one candle; gap stops use worse observed open. Missing intervals reject the label, not manufactured flat candles.",
            regimeScope = "Whole-day descriptive regime labels are for stratified reporting ONLY, never entry decisions. Directional: absolute open/close move at least65% of day range; two-sided: both running close excursions at least50% of day range; otherwise range/rotation.",
            applicationSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(CompletedLevelRetestPolicy).Assembly.Location))),
            eventPath, coverage, identities, summaries, regimeSummaries, daily
        }, Json));
    }

    private static object Metrics(Trade[] trades, decimal fee)
    {
        decimal equity = 0m, peak = 0m, drawdown = 0m;
        foreach (var trade in trades.OrderBy(t => t.ExitAt))
        { equity += trade.GrossR - fee; peak = Math.Max(peak, equity); drawdown = Math.Max(drawdown, peak - equity); }
        var won = trades.Count(t => t.GrossR - fee > 0m);
        return new { count = trades.Length, wins = won, losses = trades.Count(t => t.GrossR - fee < 0m),
            grossR = trades.Sum(t => t.GrossR), netStressR = equity,
            meanNetR = trades.Length == 0 ? (decimal?)null : equity / trades.Length,
            winRate = trades.Length == 0 ? (decimal?)null : (decimal)won / trades.Length,
            closedTradeDrawdownR = drawdown, targets2R = trades.Count(t => t.ExitReason == "Target2R"),
            stopFirst = trades.Count(t => t.ExitReason is "StopFirst" or "StopGap") };
    }
}
