using TradingSystem.Application.Risk;
using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// A chart warning is not a veto by itself. Never manufacture a premium rise
// from another strike, a missing minute or an in-progress bar.
public sealed record NiftyAfternoonWindow(DateTimeOffset EndUtc, decimal Distance, decimal MeanRange,
    int Impulses, int Continued)
{
    public DateTimeOffset FirstOpen => EndUtc.AddMinutes(-6);

    public decimal? PremiumRise(IEnumerable<StrategyPriceBar> candles)
    {
        var seen = 0;
        decimal low = decimal.MaxValue, close = 0m;
        foreach (var bar in candles)
        {
            if (bar.OpenTimeUtc < FirstOpen || bar.OpenTimeUtc >= EndUtc) continue;
            var elapsed = (bar.OpenTimeUtc - FirstOpen).Ticks;
            if (elapsed % TimeSpan.TicksPerMinute != 0 || bar.Volume <= 0 ||
                !NiftyAfternoonEntryPolicy.Valid(bar)) return null;
            var index = (int)(elapsed / TimeSpan.TicksPerMinute);
            if ((seen & (1 << index)) != 0) return null;
            seen |= 1 << index;
            if (index == 5) close = bar.Close;
            else low = Math.Min(low, bar.Low);
        }
        return seen == 0b111111 ? close - low : null;
    }
}

public static class NiftyAfternoonEntryPolicy
{
    public const string Rejection = "NiftyAfternoonExtension";

    // Calibrate the signal to the study's ten lots, including the fixed order
    // charges. This is not an order quantity or a replacement risk decision.
    public static decimal ReferenceLoss(decimal entry, decimal stop, int contractLotSize) =>
        OptionRiskBudgetPolicy.Size(entry, stop, contractLotSize, 10, "NSE").PlannedLoss;

    public static bool Reject(decimal? premiumRise, decimal entry, RiskDecisionResult risk, int contractLotSize) =>
        risk is { Approved: true, ApprovedQuantity: > 0, FinalStopLoss: > 0m } &&
        entry > risk.FinalStopLoss && premiumRise >= entry - risk.FinalStopLoss &&
        ReferenceLoss(entry, risk.FinalStopLoss, contractLotSize) >= 10_000m;

    internal static bool Valid(StrategyPriceBar b) => b.Low > 0m &&
        b.Low <= Math.Min(b.Open, b.Close) && b.High >= Math.Max(b.Open, b.Close);

    public static NiftyAfternoonWindow? Prepare(string strategyId, InstrumentType type,
        IReadOnlyList<StrategyPriceBar> bars, int intervalSeconds, DateTimeOffset endUtc)
    {
        if (intervalSeconds != 60 || bars.Count < 100 ||
            type is not (InstrumentType.CallOption or InstrumentType.PutOption) ||
            NiftyForecastPolicy.Owns(strategyId) || strategyId.StartsWith("selective-hedge-", StringComparison.Ordinal))
            return null;
        var start = IndexEntrySession.Start(DateOnly.FromDateTime(endUtc.UtcDateTime));
        var elapsed = endUtc - start;
        if (elapsed < TimeSpan.FromMinutes(255) || elapsed >= TimeSpan.FromMinutes(345) ||
            elapsed.Ticks % TimeSpan.TicksPerMinute != 0 || bars[0].OpenTimeUtc != start || !Valid(bars[0]))
            return null;

        var call = type == InstrumentType.CallOption;
        var last = bars[^1].Close;
        if (call ? last <= bars[0].Open : last >= bars[0].Open) return null;
        var boundary = call ? decimal.MinValue : decimal.MaxValue;
        for (var offset = 1; offset <= 100; offset++)
        {
            var bar = bars[^offset];
            if (bar.OpenTimeUtc != endUtc.AddMinutes(-offset) || !Valid(bar)) return null;
            if (offset is >= 6 and <= 60)
                boundary = call ? Math.Max(boundary, bar.High) : Math.Min(boundary, bar.Low);
        }
        var distance = Math.Abs(last - boundary);
        var range = MeanRange(bars, bars.Count);
        if (distance > 2m * range) return null;

        // Six completed blocks: first five minutes establish the impulse,
        // the next ten describe follow-through. The oldest range uses 10 more minutes.
        int impulses = 0, continued = 0;
        for (var block = 0; block < 6; block++)
        {
            var split = bars.Count - 10 - block * 15;
            var initial = bars[split - 1].Close;
            var push = initial - bars[split - 5].Open;
            if (Math.Abs(push) < MeanRange(bars, split)) continue;
            impulses++;
            if (push * (bars[split + 9].Close - initial) > 0m) continued++;
        }
        return impulses >= 3 && continued * 3 > impulses
            ? new(endUtc, distance, range, impulses, continued) : null;
    }

    private static decimal MeanRange(IReadOnlyList<StrategyPriceBar> bars, int end)
    {
        var total = 0m;
        for (var i = end - 15; i < end; i++) total += bars[i].High - bars[i].Low;
        return total / 15m;
    }
}
