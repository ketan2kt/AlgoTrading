using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Derived from this session alone: no state to restore or carry across broker handoffs.
// Prices are observations at closed checkpoints, never the forming candle.
public sealed record IndexSessionRead(
    decimal Open, decimal At0930, decimal? At0945, decimal? At1000,
    decimal? Midpoint, string Warning, Direction? MiddayContinuation)
{
    public const string Recovery = "opening-recovery-ce";
    public decimal? ReferenceClose { get; init; }
    public string Gap => ReferenceClose is not > 0m ? "Unknown" :
        ((Open - ReferenceClose.Value) * 100m / ReferenceClose.Value) switch
        {
            <= -0.40m => "Gap down", < -0.10m => "Minor down",
            <= 0.10m => "Flat", < 0.40m => "Minor up", _ => "Gap up"
        };

    public bool Recovered => Midpoint.HasValue && At0930 < Open && At1000 > Open;
    public bool RecoveryDue { get; private init; }

    public string OpeningState
    {
        get
        {
            if (Midpoint is not { } mid) return "No clear opening move";
            var up = At0930 > Open;
            if ((At1000 ?? At0945) is not { } price) return up ? "Opened stronger" : "Opened weaker";
            if (price == Open) return "Back at open";
            if (up != (price > Open)) return up ? "Reversed down" : "Reversed up";
            var held = up ? price >= mid : price <= mid;
            return up ? held ? "Up move held" : "Up move faded" : held ? "Down move held" : "Down move faded";
        }
    }

    public string? Midday => MiddayContinuation switch
    {
        Direction.Buy => "Midday up", Direction.Sell => "Midday down", _ => null
    };

    public int Priority(Direction side)
    {
        if (MiddayContinuation.HasValue) return side == MiddayContinuation ? 1 : 0;
        if (Warning == "None") return 0;
        return (At0930 > Open) == (side == Direction.Buy) ? -1 : 0;
    }

    public static IndexSessionRead? Read(IReadOnlyList<StrategyPriceBar> bars, DateTimeOffset close)
    {
        var start = IndexEntrySession.Start(DateOnly.FromDateTime(close.ToOffset(TimeSpan.FromMinutes(330)).Date));
        // Some sources include auction quotes before the regular session.
        if (bars.Count > 0 && bars[0].OpenTimeUtc < start)
            bars = bars.SkipWhile(b => b.OpenTimeUtc < start).ToArray();
        if (bars.Count is < 15 or > 375 || start.AddMinutes(bars.Count) != close) return null;
        for (int i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            if (b.OpenTimeUtc != start.AddMinutes(i) || b.Low <= 0 ||
                b.Low > Math.Min(b.Close, b.Open) || b.High < Math.Max(b.Close, b.Open)) return null;
        }
        var open = bars[0].Open;
        var first = bars[14].Close;
        decimal? second = bars.Count >= 30 ? bars[29].Close : null;
        decimal? third = bars.Count >= 45 ? bars[44].Close : null;
        var change = first - open;
        decimal? half = Math.Abs(change) >= open * .0015m ? open + change / 2 : null;
        var sign = Math.Sign(change);
        int n = bars.Count / 5 * 5;
        var last = bars[n - 1].Close;
        var warning = "None";
        if (half is { } mid && third is { } atTen && sign * (atTen - mid) >= 0 && n > 45)
            warning = sign * (last - open) < 0 ? "Open crossed" :
                sign * (last - mid) < 0 ? "Midpoint lost" : "None";

        // Noon to 13:55 IST: compare the last closed 5m bar with the *preceding*
        // 30m range. Carry that observation only until the next 5m checkpoint.
        Direction? midday = null;
        if (n is >= 165 and < 285)
        {
            var before = bars[n - 16].Close;
            var edge = bars.Skip(n - 35).Take(30);
            if (last >= before * 1.0015m && last > edge.Max(b => b.High)) midday = Direction.Buy;
            if (last <= before * .9985m && last < edge.Min(b => b.Low)) midday = Direction.Sell;
        }
        var read = new IndexSessionRead(open, first, second, third, half, warning, midday);
        return read with { RecoveryDue = bars.Count == 45 && read.Recovered };
    }
}
