using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// A whole closed-candle snapshot, not a chain of fallbacks. No broker calls,
// mutable state, ordering by future returns or agreement requirement.
public static class IndexChartStrategies
{
    public const string Version = "index-chart-v1";
    public const int SensexChartCount = 13;
    public const string Inside = "inside-range-release";
    public const string Sweep = "range-edge-sweep-reversal";
    public const string SessionOpen = "session-open-reclaim";
    public const string Zone = "trend-zone-retest";
    public const string Failed = "failed-breakout-reversal";

    // Compression describes the minute; it isn't a veto on every independent
    // Nifty chart. Never grant this exception to the forecast/peer/other lanes.
    public static StrategyEvaluationContext ChartContext(StrategyEvaluationContext context) =>
        context is { RelaxedNiftyEntries: true, CandleIntervalSeconds: 60, DataTradingPermitted: true,
            RegimeTradingPermitted: false, Regime: MarketRegime.LowVolatilityCompression }
            ? context with { RegimeTradingPermitted = true } : context;

    public static bool PriceOnly(string id) => id is Inside or Sweep or SessionOpen or Zone or Failed or IndexSessionRead.Recovery;

    public static IReadOnlyList<StrategySignal> Discover(ITradingStrategy portfolio,
        StrategyEvaluationContext c, IReadOnlyList<StrategyPriceBar> session, PriceActionStrategyOptions options)
        => Discover(portfolio, c, session, options, out _);

    public static IReadOnlyList<StrategySignal> Discover(ITradingStrategy portfolio,
        StrategyEvaluationContext c, IReadOnlyList<StrategyPriceBar> session, PriceActionStrategyOptions options,
        out StrategyEvaluationResult evidence)
        => Discover(portfolio, c, session, options, out evidence, out _);

    public static IReadOnlyList<StrategySignal> Discover(ITradingStrategy portfolio,
        StrategyEvaluationContext c, IReadOnlyList<StrategyPriceBar> session, PriceActionStrategyOptions options,
        out StrategyEvaluationResult evidence, out string[] scanned)
        => Discover(portfolio, c, session, options, out evidence, out scanned, out _);

    public static IReadOnlyList<StrategySignal> Discover(ITradingStrategy portfolio,
        StrategyEvaluationContext c, IReadOnlyList<StrategyPriceBar> session, PriceActionStrategyOptions options,
        out StrategyEvaluationResult evidence, out string[] scanned, out IndexSessionRead? reading)
    {
        reading = c.CandleIntervalSeconds == 60 && c.DataTradingPermitted &&
            session.Count > 0 && session[^1].Close == c.CurrentPrice
            ? IndexSessionRead.Read(session, c.ObservedAtUtc) : null;
        scanned = [];
        c = ChartContext(c);
        evidence = new(null, [!c.DataTradingPermitted ? "Chart scan blocked by data quality." :
            !c.RegimeTradingPermitted ? $"Chart scan blocked by regime: {c.Regime}." :
            "Chart scan requires 16 consecutive, valid closed minutes."]);
        if (!c.DataTradingPermitted || !c.RegimeTradingPermitted || c.CandleIntervalSeconds != 60 ||
            session.Count < 16 || session[^1].OpenTimeUtc.AddMinutes(1) != c.ObservedAtUtc ||
            session[^1].Close != c.CurrentPrice ||
            session.Any(b => b.Low <= 0 || b.Low > Math.Min(b.Open,b.Close) || b.High < Math.Max(b.Open,b.Close)) ||
            session.Zip(session.Skip(1)).Any(x => x.First.OpenTimeUtc.AddMinutes(1) != x.Second.OpenTimeUtc))
            return [];
        var picks = new List<StrategySignal>();
        // The existing portfolio includes VWAP-dependent setups. An index
        // mean is never a substitute for missing cost-weighted prices.
        var scans = c.Vwap > 0 ? portfolio.Scan(c) : [];
        scanned = scans.Select(scan => scan.Id).ToArray();
        foreach (var scan in scans)
            if (scan.Result.Signal is { } candidate) picks.Add(candidate);
        var failures = scans.SelectMany(x => x.Result.FailedConditions
            .Select(reason => $"{x.Id}: {reason}")).ToList();
        evidence = new(null, failures)
        {
            SpentOpeningBreak = scans.Select(x => x.Result.SpentOpeningBreak).FirstOrDefault(x => x.HasValue)
        };

        var bars = session.TakeLast(15).ToArray();
        decimal atr = EntryOpportunityPolicy.Atr(bars[..^1]);
        if (atr <= 0m) return picks;
        scanned = [..scanned, Inside, Sweep, SessionOpen, Zone, Failed, IndexSessionRead.Recovery];
        var current = bars[^1];
        var prior = bars[^2];
        decimal reach = FirstEntryTimingPolicy.MaximumTriggerExtensionAtr * atr;
        // A single 10:00 IST decision, not a new opportunity on each later close.
        // Use the same chart admission limits, including maximum distance from the open.
        if (reading is { RecoveryDue: true } recovery &&
            c.LastEntryFor(IndexSessionRead.Recovery) is null &&
            c.TradesByStrategyToday.GetValueOrDefault(IndexSessionRead.Recovery) == 0)
            Add(IndexSessionRead.Recovery, Direction.Buy, recovery.Open, recovery.Open,
                $"Opening recovery CE: 09:30 {recovery.At0930} after a fall of at least 0.15%; 10:00 {current.Close} above open {recovery.Open}.");
        foreach (var setup in SensexLevelEntryPolicy.Patterns(bars, atr))
            Add(setup.Name == SensexLevelEntryPolicy.Pullback ? Zone : Failed,
                setup.Side, setup.Level, setup.Boundary, setup.Reason);
        foreach (var side in new[]{ Direction.Buy, Direction.Sell })
        {
            bool call = side == Direction.Buy;
            decimal sign = call ? 1 : -1;
            decimal Top(StrategyPriceBar b) => call ? b.High : -b.Low;
            decimal Bottom(StrategyPriceBar b) => call ? b.Low : -b.High;
            var price = sign * current.Close;
            if (price <= sign * current.Open || price <= sign * prior.Close) continue;

            var mother = bars[^3];
            if (prior.High < mother.High && prior.Low > mother.Low &&
                Top(mother) - Bottom(mother) <= atr && price > Top(mother))
                Add(Inside,side,sign*Top(mother),sign*Bottom(prior),"Closed above the directional edge of a compressed inside bar.");

            var edge = bars[..^2].Min(Bottom);
            if (Bottom(prior) < edge && sign*prior.Close > edge && Bottom(current) > Bottom(prior) &&
                price > Top(prior))
                Add(Sweep,side,sign*Top(prior),sign*Bottom(prior),"Swept the previous range and cleared the rejection candle.");

            decimal open = sign * session[0].Open;
            if (bars[..^2].TakeLast(4).All(b=>sign*b.Close < open) && sign*prior.Close > open &&
                Bottom(current) <= open && price > Top(prior))
                Add(SessionOpen,side,sign*Top(prior),sign*Bottom(current),"Reclaimed the session open and held the first retest.");
        }
        return picks;

        void Add(string id, Direction side, decimal level, decimal boundary, string reason)
        {
            var sign = side == Direction.Buy ? 1m : -1m;
            var risk = sign * (current.Close-boundary);
            var distance = sign*(current.Close-level);
            // The pattern exists. Record its first failed guard, distinct
            // from a chart which never produced a pattern at all.
            var rejection = risk <= 0 ? $"InvalidBoundary: risk {risk}" :
                distance <= 0 ? $"TriggerNotCleared: distance {distance}" :
                distance > reach ? $"BeyondEntryReach: {distance} > {reach}" :
                c.RegimeConfidence < options.MinimumScore ? $"Confidence: {c.RegimeConfidence} < {options.MinimumScore}" :
                c.LastEntryFor(id) is { } last && c.ObservedAtUtc-last < TimeSpan.FromMinutes(options.CooldownMinutes)
                    ? $"Cooldown: last entry {last:O}, minimum {options.CooldownMinutes} minutes" :
                options.EnforceDailyTradeLimits && c.TradesToday >= options.MaximumTradesPerDay
                    ? $"DailyTradeLimit: {options.MaximumTradesPerDay}" :
                options.EnforceDailyTradeLimits && c.TradesByStrategyToday.GetValueOrDefault(id) >= options.MaximumTradesPerStrategyPerDay
                    ? $"SetupTradeLimit: {options.MaximumTradesPerStrategyPerDay}" : null;
            if (rejection != null)
            {
                failures.Add($"{id} {(side == Direction.Buy ? "CE" : "PE")}: {rejection}");
                return;
            }
            var target = current.Close + sign*risk*options.RewardToRiskRatio;
            picks.Add(new StrategySignal(Guid.NewGuid(),id,Version,c.InstrumentId,side,SignalEntryType.Market,
                current.Close,boundary,target,options.RewardToRiskRatio,c.RegimeConfidence,c.Regime,
                [reason],["Lost the confirmed level."],c.ObservedAtUtc,c.ObservedAtUtc.AddSeconds(options.SignalExpirySeconds))
                { IndexConfirmationLevel=level,RetestChaseBoundary=level+sign*reach });
        }
    }

    public static IReadOnlyList<StrategySignal> ForSensex(ITradingStrategy portfolio, Guid instrument,
        DecisionFeatureSnapshotV2 snapshot, IReadOnlyList<StrategyPriceBar> bars, PriceActionStrategyOptions options,
        IReadOnlyList<(string Strategy, DateTimeOffset Entry)> history)
        => ForSensex(portfolio, instrument, snapshot, bars, options, history, out _);

    public static IReadOnlyList<StrategySignal> ForSensex(ITradingStrategy portfolio, Guid instrument,
        DecisionFeatureSnapshotV2 snapshot, IReadOnlyList<StrategyPriceBar> bars, PriceActionStrategyOptions options,
        IReadOnlyList<(string Strategy, DateTimeOffset Entry)> history, out string[] scanned)
        => ForSensex(portfolio, instrument, snapshot, bars, options, history, out scanned, out _);

    public static IReadOnlyList<StrategySignal> ForSensex(ITradingStrategy portfolio, Guid instrument,
        DecisionFeatureSnapshotV2 snapshot, IReadOnlyList<StrategyPriceBar> bars, PriceActionStrategyOptions options,
        IReadOnlyList<(string Strategy, DateTimeOffset Entry)> history, out string[] scanned, out IndexSessionRead? reading)
    {
        var regime = snapshot.State.State switch
        {
            IntradayMarketStateV2.BullTrend => MarketRegime.StrongBullishTrend,
            IntradayMarketStateV2.BearTrend => MarketRegime.StrongBearishTrend,
            IntradayMarketStateV2.StructuredRange => MarketRegime.RangeBound,
            IntradayMarketStateV2.Expansion => MarketRegime.HighVolatilityExpansion,
            IntradayMarketStateV2.Compression => MarketRegime.LowVolatilityCompression,
            _ => MarketRegime.Uncertain
        };
        var recent = bars.TakeLast(30).ToArray();
        var context = new StrategyEvaluationContext(instrument, snapshot.CandleTimeUtc.AddMinutes(1),
            snapshot.Price, snapshot.OpeningRangeHigh, snapshot.OpeningRangeLow, snapshot.RelativeVolume,
            regime, snapshot.State.Bias, snapshot.State.Confidence,
            snapshot.State.State != IntradayMarketStateV2.Unavailable, true, null, history.Count)
        {
            LastEntryByStrategy = history.GroupBy(x => x.Strategy).ToDictionary(g => g.Key, g => g.Max(x => x.Entry)),
            TradesByStrategyToday = history.GroupBy(x => x.Strategy).ToDictionary(g => g.Key, g => g.Count()),
            Vwap = snapshot.Vwap, FastEma = snapshot.FastEma, SlowEma = snapshot.SlowEma,
            AtrPercent = snapshot.AtrPercent, RecentCandles = recent,
            MarketStructure = MarketStructureAnalyzer.Analyze(recent)
        };
        return Discover(portfolio, context, bars, options, out _, out scanned, out reading);
    }

    public static IReadOnlyList<SensexEntrySelection> QualifySensex(IEnumerable<StrategySignal> candidates,
        IReadOnlyList<StrategyPriceBar> bars, DateTimeOffset now,
        Func<SensexEntrySelection,EntryOpportunityReadiness> readiness)
    {
        var results=new List<SensexEntrySelection>();
        foreach(var s in candidates)
        {
            if(now<s.MarketDataTimestampUtc || now>=s.ExpiresAtUtc)continue;
            var item=new SensexEntrySelection(new(s.Direction,s.Confidence,s.StrategyId,s.SupportingReasons),
                true,false,null,null);
            var plan=MarketOptionPositionPolicy.ExitPlan("sensex",s.StrategyId);
            var result=EntryOpportunityPolicy.Select("sensex",bars,60,
                [new EntryOpportunityRoute<SensexEntrySelection>(item,s.Direction,s.StrategyId,
                    EntryOpportunityPolicy.Playbook(s.StrategyId),s.ProposedStopLoss,plan,
                    MarketOptionPositionPolicy.AllowsTargetExtension(s.StrategyId))
                    {AcceptanceLevel=s.IndexConfirmationLevel,
                     MinimumEntry=s.Direction==Direction.Sell?s.RetestChaseBoundary:s.IndexConfirmationLevel,
                     MaximumEntry=s.Direction==Direction.Buy?s.RetestChaseBoundary:s.IndexConfirmationLevel}],readiness);
            if(result.Opportunity is {} intent)
                results.Add(item with {Opportunity=intent with { ExpiresAtUtc=Earlier(intent.ExpiresAtUtc,s.ExpiresAtUtc) }});
        }
        return results;
    }

    public static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b)=>a < b ? a : b;
}
