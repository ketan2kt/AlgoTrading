using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Only an already selected long option is compared, never two different ATM strikes.
public sealed record PremiumResponseWindow(DateTimeOffset EndUtc, decimal IndexMove, int LookbackMinutes, string Exchange)
{
    public DateTimeOffset LastOpen => EndUtc.AddMinutes(-1);
    public DateTimeOffset FirstOpen => LastOpen.AddMinutes(-LookbackMinutes);
    public decimal RequiredGain => IndexMove * .25m;

    public PremiumResponseResult Measure(IEnumerable<StrategyPriceBar> optionMinutes, string source)
    {
        decimal? first = null, last = null;
        foreach (var bar in optionMinutes)
        {
            if (bar.OpenTimeUtc != FirstOpen && bar.OpenTimeUtc != LastOpen) continue;
            if (bar.Volume <= 0 || bar.Low <= 0 || bar.High < Math.Max(bar.Open, bar.Close) ||
                bar.Low > Math.Min(bar.Open, bar.Close))
                return Missing("Invalid or untraded option minute", source);
            ref var value = ref (bar.OpenTimeUtc == FirstOpen ? ref first : ref last);
            if (value.HasValue) return Missing("Ambiguous option minute", source);
            value = bar.Close;
        }
        if (!first.HasValue || !last.HasValue) return Missing("Missing option minute", source);
        return new(this, source, first, last, null);
    }

    public PremiumResponseResult Missing(string reason, string source) => new(this, source, null, null, reason);
}

public sealed record PremiumResponseResult(PremiumResponseWindow Window, string Source,
    decimal? FirstClose, decimal? LastClose, string? Unavailable)
{
    public decimal? Gain => LastClose - FirstClose;
    public bool Reject => Unavailable is null && Gain < Window.RequiredGain;
    public string Reason(string symbol) => FormattableString.Invariant(
        $"{symbol}: {Window.LookbackMinutes}-minute index move {Window.IndexMove:F2} points in favour, premium change {Gain:F2}, required {Window.RequiredGain:F2} ({Source}).");
}

public static class OptionPremiumResponsePolicy
{
    public const string Rejection = "WeakPremiumResponse";

    public static PremiumResponseWindow? Prepare(string market, InstrumentType type,
        IReadOnlyList<StrategyPriceBar> bars, int intervalSeconds, DateTimeOffset endUtc)
    {
        if (intervalSeconds != 60 || bars.Count < 15 ||
            type is not (InstrumentType.CallOption or InstrumentType.PutOption)) return null;
        var minutes = market switch
        {
            "nifty" when type == InstrumentType.PutOption => 5,
            "bank-nifty" => 5,
            "sensex" => 10,
            _ => 0
        };
        if (minutes == 0) return null;

        decimal ranges = 0;
        for (var i = 1; i <= 14; i++)
        {
            var b = bars[^i];
            if (b.OpenTimeUtc != endUtc.AddMinutes(-i) || !IndexEntrySession.Regular(b.OpenTimeUtc) ||
                b.Low <= 0 || b.Low > Math.Min(b.Open, b.Close) || b.High < Math.Max(b.Open, b.Close)) return null;
            ranges += b.High - b.Low;
        }
        var move = (bars[^1].Close - bars[^(minutes + 1)].Close) * (type == InstrumentType.CallOption ? 1 : -1);
        return move > 0 && move >= ranges / 14m
            ? new(endUtc, move, minutes, market == "sensex" ? "BSE" : "NSE")
            : null;
    }
}
