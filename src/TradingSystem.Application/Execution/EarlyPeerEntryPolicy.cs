using TradingSystem.Application.MarketData;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Supplemental peer discovery only. Prefixes end on the same completed minute.
// The price unit is the preceding 14 high-low ranges, excluding the trigger.
public static class EarlyPeerEntryPolicy
{
    public const string SensexRoute = "sensex-failed-countermove";
    public const string Opened = "EarlyPeerOpened";
    private const string SensexManagement = "Sensex controlled early pullback";

    public static bool Aligned(IReadOnlyList<StrategyPriceBar> bars, DateTimeOffset end)
    {
        if (bars.Count is < 46 or > 344 || bars[^1].OpenTimeUtc.AddMinutes(1) != end ||
            bars[0].OpenTimeUtc != IndexEntrySession.Start(DateOnly.FromDateTime(end.UtcDateTime))) return false;
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            if (b.OpenTimeUtc != bars[0].OpenTimeUtc.AddMinutes(i) || b.Low <= 0 ||
                b.High < Math.Max(b.Open,b.Close) || b.Low > Math.Min(b.Open,b.Close)) return false;
        }
        return true;
    }

    private readonly record struct Minute(IReadOnlyList<StrategyPriceBar> Bars, int Index, decimal Sign = 1m)
    {
        public decimal Price => Bars[Index].Close;
        public decimal Change(int minutes) => Sign*(Price - Bars[Index-minutes].Close);
        public decimal Unit => Bars.Skip(Index-14).Take(14).Average(b => b.High-b.Low);
        public decimal OpeningGap => Sign*(Bars.Take(5).Average(b => b.Close) - Price);
        public bool BelowMean => Sign*(Price-Bars.Take(Index).Average(b => b.Close)) < 0;
        public bool Room => Sign > 0 ? Price - Bars.Skip(Index-14).Take(15).Min(b => b.Low) > Unit
            : Bars.Skip(Index-14).Take(15).Max(b => b.High) - Price > Unit;
        public bool WeakBounce => Unit > 0 && BelowMean && OpeningGap > 0 && Change(5) < -Unit && Change(1) > 0;
    }

    public static decimal IndexReference(IReadOnlyList<StrategyPriceBar> bars) =>
        bars.TakeLast(40).Average(b => (b.High + b.Low + b.Close) / 3m);

    public static MarketStateAssessmentV2 PriceState(IReadOnlyList<StrategyPriceBar> bars)
    {
        // The cash index has no traded volume. Match the study's unweighted
        // 40-bar typical price; do not substitute futures or equity volume.
        var closes = bars.Select(b => b.Close).ToArray();
        return MarketStateRouterV2.Analyze(bars, IndexReference(bars),
            TechnicalIndicators.ExponentialMovingAverage(closes,9),
            TechnicalIndicators.ExponentialMovingAverage(closes,21));
    }

    public static Direction? SensexSide(IReadOnlyList<StrategyPriceBar> bars, DateTimeOffset end,
        MarketStateAssessmentV2 state)
    {
        if (!Aligned(bars,end) || state.Bias is not (Direction.Sell or Direction.Buy) ||
            ProfessionalTradeFramework.Map(state) is not (ProfessionalTradeRegime.Directional
                or ProfessionalTradeRegime.Range or ProfessionalTradeRegime.Transition)) return null;
        var sign = state.Bias == Direction.Sell ? 1m : -1m;
        var s = new Minute(bars,bars.Count-1,sign);
        return s.Unit > 0 && s.BelowMean && s.Change(1) < 0 && s.Change(1) > -2.5m*s.Unit &&
            s.Change(2) < 0 && (sign*(bars[^2].Close-bars[^3].Close) > 0 ||
                               sign*(bars[^3].Close-bars[^4].Close) > 0) ? state.Bias : null;
    }

    public static bool SensexPeers(IReadOnlyList<StrategyPriceBar> nifty,
        IReadOnlyList<StrategyPriceBar> sensex,
        DateTimeOffset end, Direction side)
    {
        if (side is not (Direction.Sell or Direction.Buy) || !Aligned(nifty,end) ||
            !Aligned(sensex,end)) return false;
        var sign = side == Direction.Sell ? 1m : -1m;
        if (sign*(nifty[^1].Close-nifty[^2].Close) >= 0) return false;
        var i = sensex.Count - 1;
        IReadOnlyList<StrategyPriceBar>[] indices = [nifty,sensex];
        bool Bounce(int j)
        {
            var s = new Minute(sensex,j,sign);
            return s.Change(2) < 0 && s.Room && indices.All(b => new Minute(b,j,sign).WeakBounce);
        }
        var immediate = Bounce(i-1);
        if (immediate && new Minute(sensex,i,sign).OpeningGap > 0) return true;
        if (!immediate && !Bounce(i-2)) return false;
        var latest = indices.Select(b => new Minute(b,i,sign)).ToArray();
        return latest.All(b => b.OpeningGap > 6m*b.Unit) || latest.All(b => b.Change(15) < 0);
    }

    public static SensexEntrySelection OfferSensex(SensexEntrySelection current,
        IReadOnlyList<StrategyPriceBar> bars, Direction side, decimal? previousNet,
        Func<SensexEntrySelection,EntryOpportunityReadiness> readiness)
    {
        if (side is not (Direction.Sell or Direction.Buy) || !current.Unclaimed || current.Candidate.Direction != null || previousNet is not > 0 || bars.Count < 46)
            return current;
        var candidate = new SensexEntrySelection(new(side,.60m,SensexManagement,
            [$"{SensexRoute}: synchronized counter-move failed after a profitable regular close."]),true,false,null,null);
        var choice = Select("sensex",SensexManagement,SensexManagement,side,bars,candidate,readiness);
        return choice is null ? current : candidate with { Opportunity = choice };
    }

    private static EntryOpportunity? Select<T>(string market, string route, string strategy, Direction side,
        IReadOnlyList<StrategyPriceBar> bars, T candidate, Func<T,EntryOpportunityReadiness> readiness) where T : class
    {
        var choice = EntryOpportunityPolicy.Select(market,bars,60,
            [new EntryOpportunityRoute<T>(candidate,side,route,EntryOpportunityPlaybook.Continuation,
                side == Direction.Sell ? bars.TakeLast(5).Max(b => b.High) : bars.TakeLast(5).Min(b => b.Low),
                MarketOptionPositionPolicy.ExitPlan(market,strategy),
                MarketOptionPositionPolicy.AllowsTargetExtension(strategy))],readiness);
        return choice.Opportunity is { } intent
            ? intent with { ExpiresAtUtc = intent.PatternAtUtc.AddMinutes(1).AddTicks(-1) } : null;
    }
}
