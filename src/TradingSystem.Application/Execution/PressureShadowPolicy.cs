using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public sealed record PressureWindow(string Provider, string Contract, DateTimeOffset EndUtc,
    DateTimeOffset LastUtc, int? Buy, int? PreviousBuy, int? FiveMinuteBuy, int? FifteenMinuteBuy,
    int Samples, int CoveragePercent, int Flips, string Confidence)
{
    public string? Market { get; init; }

    // Groww's detailed stream has no last trade size. A legacy/estimated
    // Groww percentage must not become actionable just by changing its grade.
    public bool SingleLotEvidence { get; init; }

    public bool QualifiedAt(DateTimeOffset end) =>
        (Provider == "Upstox" || Provider == "Groww" && SingleLotEvidence) &&
        !string.IsNullOrWhiteSpace(Contract) && EndUtc == end &&
        LastUtc < end && end - LastUtc <= TimeSpan.FromSeconds(8) &&
        CoveragePercent is >= 40 and <= 100 && Samples >= 8 &&
        (Confidence == "Medium" || Confidence == "High" && Samples >= 20 && CoveragePercent >= 80) &&
        Buy is >= 0 and <= 100 && PreviousBuy is >= 0 and <= 100 &&
        FiveMinuteBuy is >= 0 and <= 100 && FifteenMinuteBuy is null or (>= 0 and <= 100);
}

public sealed record PressureOpinion(string Action, string Reason, Direction? Side);

// An observation, never an order or a permission. Percentages describe the classified
// part of observed futures volume, not the probability of a winning option trade.
public static class PressureShadowPolicy
{
    public static PressureOpinion Evaluate(IReadOnlyList<StrategyPriceBar> bars, DateTimeOffset end,
        Direction? selected, PressureWindow? frame)
    {
        if (frame is not { Buy: int buy, PreviousBuy: int before, FiveMinuteBuy: int five } ||
            !frame.QualifiedAt(end))
            return new("Unrated", "InsufficientPressure", selected);
        if (bars.Count < 6) return new("Unrated", "WarmingUp", selected);
        for (var i = 1; i <= 6; i++)
        {
            var candle = bars[^i];
            if (candle.OpenTimeUtc != end.AddMinutes(-i) || candle.Low <= 0 ||
                candle.High < Math.Max(candle.Open, candle.Close) || candle.Low > Math.Min(candle.Open, candle.Close))
                return new("Unrated", "UnalignedCandles", selected);
        }

        var current = bars[^1];
        var prior = bars[^2];
        var range = current.High - current.Low;
        var low = prior.Low;
        var high = prior.High;
        for (var i = 3; i <= 6; i++)
        {
            low = Math.Min(low, bars[^i].Low);
            high = Math.Max(high, bars[^i].High);
        }
        if (range == 0 || high == low) return new("Neutral", "NoRange", selected);
        if (frame.Flips >= 3) return new("Watch", "UnstablePressure", selected);
        var direction = selected ?? (buy >= 60 ? Direction.Buy : Direction.Sell);
        var call = direction == Direction.Buy;
        var strength = call ? buy : 100 - buy;
        var previous = call ? before : 100 - before;
        var aligned = (call ? five : 100 - five) >= 50 &&
            (frame.FifteenMinuteBuy is not int longer || (call ? longer : 100 - longer) >= 45);
        var closeLocation = (call ? current.Close - current.Low : current.High - current.Close) / range;
        var advancing = call ? current.Close > Math.Max(prior.Close, current.Open)
            : current.Close < Math.Min(prior.Close, current.Open);
        var breaks = call ? current.Close > high : current.Close < low;
        var rejected = call ? current.High >= high && current.Close < high :
            current.Low <= low && current.Close > low;
        var held = call ? current.Low >= low && prior.Close < bars[^3].Close &&
            current.Close > (prior.High + prior.Low) / 2 :
            current.High <= high && prior.Close > bars[^3].Close &&
            current.Close < (prior.High + prior.Low) / 2;

        if (selected != null)
        {
            // Even a close just over the level can give back most of its
            // breakout. A clean advancing close is not a veto on flow alone.
            var clearance = call ? current.Close - high : low - current.Close;
            var giveback = call ? current.High - current.Close : current.Close - current.Low;
            if (breaks && closeLocation <= 0.45m && giveback > clearance &&
                strength <= 40 && previous >= 55)
                return new("Wait", "WeakBreakWithPressureReversal", selected);
            if (rejected && closeLocation <= 0.45m)
            {
                if (strength >= 65 && !advancing) return new("Wait", "AbsorbedAtExtreme", selected);
                if (strength <= 40 && previous >= 55) return new("Wait", "PressureReversed", selected);
                return new("Watch", "RejectedExtreme", selected);
            }
            if (strength <= 40 && advancing) return new("Watch", "CandleDivergence", selected);
            if (previous >= 65 && strength <= 50 && !advancing) return new("Watch", "Fading", selected);
            if (aligned && advancing && breaks && strength >= 60 && strength > previous)
                return new("Confirm", "Breakout", selected);
        }
        if (aligned && held && !breaks && advancing && closeLocation >= 0.65m &&
            strength >= 60 && previous <= 45)
            return new(selected == null ? "Early" : "Confirm", "PullbackTurn", direction);
        return new("Neutral", "NoConfluence", selected);
    }
}
