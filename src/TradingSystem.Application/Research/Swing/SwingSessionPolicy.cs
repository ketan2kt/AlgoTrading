using TradingSystem.Application.Execution;

namespace TradingSystem.Application.Research.Swing;

public sealed record SwingMinute(DateTimeOffset Start, decimal Open, decimal High, decimal Low,
    decimal Close, long Volume, decimal OpenInterest);

public sealed record SwingSessionScan(DateTimeOffset ClosedAt, string Status, string? Setup = null,
    decimal? Invalidation = null, SwingScannerRow? Pick = null);

// A new decision after a completed 15-minute bar, never an extension of yesterday's plan.
public static class SwingSessionPolicy
{
    public const int MaxContracts = 4;
    public static DateTimeOffset? LatestClose(DateTimeOffset now)
    {
        var local = SwingAutomationPolicy.India(now);
        if (!SwingAutomationPolicy.ExchangeOpen(now) || local.TimeOfDay < new TimeSpan(9, 45, 0) ||
            local.TimeOfDay >= new TimeSpan(15, 0, 0)) return null;
        return new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, local.Minute / 15 * 15, 0, local.Offset);
    }

    public static bool Fresh(DateTimeOffset closedAt, DateTimeOffset now) =>
        LatestClose(now) == closedAt && now >= closedAt && now < closedAt.AddMinutes(3);

    public static SwingContract[] Universe(SwingSignal signal, IEnumerable<SwingContract> contracts) =>
        SwingMultiplierPolicy.Universe(signal, contracts.Where(c => c.Expiry.DayNumber - signal.Date.DayNumber <= 14))
            .Take(MaxContracts).ToArray();

    public static SwingSignal? Detect(string market, IReadOnlyList<SwingDay> history, IReadOnlyList<SwingPriceBar> bars)
    {
        if (history.Count < 20 || bars.Count < 2) return null;
        var last = bars[^1];
        var previous = bars[^2];
        var date = DateOnly.FromDateTime(SwingAutomationPolicy.India(last.At).DateTime);
        if (history[^1].Date >= date) return null;
        var today = new SwingDay(date, bars[0].Open, bars.Max(x => x.High), bars.Min(x => x.Low), last.Close);
        var signal = SwingMultiplierPolicy.Detect(market, [.. history, today]);
        if (signal is null) return null;
        var sign = signal.Right == "CE" ? 1 : -1;
        if (sign * (last.Close - today.Open) <= 0) return null;

        // Continuation after reclaim for Nifty. Sensex needs a break away from
        // repeatedly defended support/resistance, back towards the daily mean.
        var aligned = sign * (last.Close - signal.Ema20) > 0;
        var confirmed = market switch
        {
            "NIFTY" => aligned && sign * (last.Close - previous.Close) > 0,
            "SENSEX" => !aligned && signal.Setup.StartsWith("Repeated", StringComparison.Ordinal)
                && (sign > 0 ? last.Close > previous.High : last.Close < previous.Low),
            _ => false
        };
        return confirmed ? signal with { Setup = "Fresh" + signal.Setup } : null;
    }

    public static bool OptionConfirms(string market, decimal close, decimal priorHigh, decimal interest, decimal priorInterest) =>
        priorHigh > 0 && close > priorHigh &&
        (market == "NIFTY" || market == "SENSEX" && priorInterest > 0 && interest > priorInterest);

    public static SwingPriceBar[] IndexBars(IEnumerable<SwingMinute> minutes, DateTimeOffset closedAt)
    {
        var end = SwingAutomationPolicy.India(closedAt);
        var start = end.Date.AddHours(9).AddMinutes(15);
        var opening = new DateTimeOffset(start, end.Offset);
        var rows = minutes.Where(m => m.Start >= opening && m.Start < end).OrderBy(m => m.Start).ToArray();
        if (LatestClose(end) != end || rows.Length != (end - opening).TotalMinutes ||
            rows.Where((m, i) => m.Start != opening.AddMinutes(i) || !Valid(m)).Any()) return [];
        return rows.Chunk(15).Select(b => new SwingPriceBar(b[0].Start, b[0].Open, b.Max(x => x.High),
            b.Min(x => x.Low), b[^1].Close, 0, 15)).ToArray();
    }

    private static bool Valid(SwingMinute m) => m.Low > 0 && m.High >= Math.Max(m.Open, m.Close) &&
        m.Low <= Math.Min(m.Open, m.Close) && m.Volume >= 0 && m.OpenInterest >= 0;

    public static SwingMinute[] OptionMinutes(IEnumerable<SwingMinute> minutes, DateTimeOffset closedAt)
    {
        var end = SwingAutomationPolicy.India(closedAt);
        var opening = new DateTimeOffset(end.Date.AddHours(9).AddMinutes(15), end.Offset);
        var rows = minutes.Where(m => m.Start >= opening && m.Start < end && m.Volume > 0)
            .OrderBy(m => m.Start).ToArray();
        if (rows.Length == 0 || rows[^1].Start != end.AddMinutes(-1) ||
            rows.Any(m => !Valid(m) || m.Start.Ticks % TimeSpan.TicksPerMinute != 0) ||
            rows.DistinctBy(m => m.Start).Count() != rows.Length) return [];
        return rows;
    }

    public static SwingSessionScan Rank(SwingSignal signal, DateTimeOffset closedAt,
        IReadOnlyDictionary<SwingContract, SwingMinute[]> candidates)
    {
        var quotes = candidates.Where(p => p.Value.Length > 0).ToArray();
        SwingSessionScan Result(string status, SwingScannerRow? pick = null) =>
            new(closedAt, status, signal.Setup, signal.Invalidation, pick);
        if (quotes.Length == 0) return Result("MissingOptions");
        var rows = SwingMultiplierPolicy.Rank(signal, quotes.Select(pair =>
        {
            var bars = pair.Value;
            return new SwingContractSnapshot(pair.Key, new(signal.Date, bars[0].Open,
                bars.Max(m => m.High), bars.Min(m => m.Low), bars[^1].Close, bars.Sum(m => m.Volume), bars[^1].OpenInterest));
        }));
        if (rows.Length == 0) return Result("NoEligibleContract");

        // Confirm only the ranked contract. Do not shop for a more expensive fallback.
        var pick = rows[0];
        var history = quotes.Single(c => c.Key.Key == pick.Contract).Value;
        var prior = history.Where(m => m.Start >= closedAt.AddMinutes(-30) && m.Start < closedAt.AddMinutes(-15)).ToArray();
        if (prior.Length == 0 || !OptionConfirms(signal.Market, pick.EntryReference, prior.Max(m => m.High),
                history[^1].OpenInterest, prior[^1].OpenInterest)) return Result("Unconfirmed");
        return Result("Candidate", pick with
        {
            EntryPlan = new(1, 0m, TimeOnly.FromDateTime(SwingAutomationPolicy.India(closedAt).AddMinutes(3).DateTime),
                "Only this session, within three minutes of confirmation and at or below the observed premium.", false)
        });
    }
}
