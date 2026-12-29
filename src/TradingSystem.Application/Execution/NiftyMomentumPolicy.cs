using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public static class NiftyMomentumPolicy
{
    public const string Primary = "nifty-momentum-onset";
    public const string Pullback = "nifty-momentum-pullback";
    public static bool Owns(string id) => StrategyEvaluationContext.SetupId(id) is Primary or Pullback;

    public static bool TimeLimitReached(StrategySignal signal, DateTimeOffset now) =>
        Owns(signal.StrategyId) && (now >= signal.MarketDataTimestampUtc.AddMinutes(
            StrategyEvaluationContext.SetupId(signal.StrategyId) == Primary ? 120 : 60) ||
            now >= IndexEntrySession.Start(DateOnly.FromDateTime(signal.MarketDataTimestampUtc.UtcDateTime)).AddMinutes(360));

    public sealed record Reference(decimal Range, decimal PreviousClose, decimal MedianOpenMove);
    public sealed record Peer(decimal Open, decimal FiveAgo, decimal FifteenAgo, decimal Last,
        decimal LastFiveOpen, decimal Range)
    {
        internal bool Valid => Open > 0 && FiveAgo > 0 && FifteenAgo > 0 && Last > 0 && LastFiveOpen > 0 && Range > 0;
    }

    public sealed record Pair(decimal Call, decimal Put, decimal? EarlierCall, decimal? EarlierPut, int Days)
    {
        public bool Available => Call > 0 && Put > 0 && Days is >= 1 and <= 8;
    }

    public static bool Checkpoint(DateTimeOffset open, DateTimeOffset at, int n) =>
        n is >= 20 and <= 325 && n % 5 == 0 && open == IndexEntrySession.Start(DateOnly.FromDateTime(open.UtcDateTime))
        && at == open.AddMinutes(n);

    // Filter on already available candles before requesting either option history.
    public static bool NeedsPair(IReadOnlyList<StrategyPriceBar> bars, Reference basis, Peer sensex, int onsets, int pullbacks) =>
        bars.Count is >= 20 and <= 325 && basis.Range > 0 && sensex.Valid &&
        (PullbackSide(bars, sensex, pullbacks) != 0);

    private static int PullbackSide(IReadOnlyList<StrategyPriceBar> bars, Peer sensex, int pullbacks)
    {
        var n = bars.Count;
        var close = bars[^1].Close;
        if (n < 105 || pullbacks >= 1) return 0;
        var earlier = bars.Take(n - 5);
        var high = earlier.Max(b => b.High);
        var low = earlier.Min(b => b.Low);
        var zone = .18m * (high - low);
        var last = bars.TakeLast(5);
        var min = last.Min(b => b.Low);
        var max = last.Max(b => b.High);
        var peerVote = Math.Sign(sensex.Last - sensex.LastFiveOpen);
        if (min > low && min < low + zone && close > bars[^5].Open && peerVote < 0)
            return -1;
        if (max < high && max > high - zone && close < bars[^5].Open && peerVote > 0)
            return 1;
        return 0;
    }

    // A pullback is a small five-minute bounce near the *prior* session low
    // or retreat near the prior high, against the direction of Sensex.
    public static StrategySignal? Evaluate(StrategyEvaluationContext ctx, IReadOnlyList<StrategyPriceBar> bars,
        Reference basis, Peer sensex, Pair prices, int onsets, int pullbacks)
    {
        var n = bars.Count;
        if (n == 0 || !Checkpoint(bars[0].OpenTimeUtc, ctx.ObservedAtUtc, n) ||
            !ctx.DataTradingPermitted || !ctx.RegimeTradingPermitted || ctx.CandleIntervalSeconds != 60 ||
            basis.Range <= 0 || basis.PreviousClose <= 0 || basis.MedianOpenMove < 0 ||
            !prices.Available || !sensex.Valid || ctx.CurrentPrice != bars[^1].Close ||
            onsets < 0 || pullbacks < 0 || onsets + pullbacks >= 4) return null;
        for (var k = 0; k < n; k++)
        {
            var bar = bars[k];
            if (bar.OpenTimeUtc != bars[0].OpenTimeUtc.AddMinutes(k) || bar.Low <= 0 ||
                bar.Low > Math.Min(bar.Open, bar.Close) || bar.High < Math.Max(bar.Open, bar.Close)) return null;
        }
        var close = ctx.CurrentPrice;
        return PullbackSide(bars, sensex, pullbacks) switch
        {
            -1 => Signal(Pullback, -1, "Bounce near the session low while Sensex is falling."),
            1 => Signal(Pullback, 1, "Pullback near the session high while Sensex is rising."),
            _ => null
        };

        StrategySignal? Signal(string id, int sign, string reason)
        {
            var stop = sign == 1 ? bars.TakeLast(5).Min(b => b.Low) : bars.TakeLast(5).Max(b => b.High);
            var distance = sign * (close - stop);
            if (distance <= 0) return null;
            return new(Guid.NewGuid(), id, "1", ctx.InstrumentId, sign == 1 ? Direction.Buy : Direction.Sell,
                SignalEntryType.Market, close, stop, close + sign * 2 * distance, 2m, ctx.RegimeConfidence,
                ctx.Regime, [reason], ["Five-minute structure invalidated."], ctx.ObservedAtUtc, ctx.ObservedAtUtc.AddMinutes(1));
        }
    }
}
