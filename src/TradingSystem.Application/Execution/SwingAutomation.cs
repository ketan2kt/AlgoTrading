using TradingSystem.Application.Research.Swing;

namespace TradingSystem.Application.Execution;

public sealed record SwingExecutableQuote(decimal Last, decimal Bid, decimal Ask, long BidSize, long AskSize, DateTimeOffset SourceAt);
public sealed record SwingPendingSetup(DateOnly SignalDate, SwingScannerRow Contract, decimal Invalidation,
    decimal? Reference, DateTimeOffset? ReferenceAt, DateOnly? LastSession, int Sessions,
    decimal? DecisionFloor, string Setup)
{
    public DateTimeOffset? LastObservedAt { get; init; }
    public DateTimeOffset? SessionClose { get; init; }
}
public sealed record SwingAutomationSnapshot(string Market, string Status, string Detail, DateTimeOffset CheckedAt,
    SwingScannerBoard? Scan, SwingPendingSetup? Pending, DateOnly? LastConsumedSignal,
    Guid? PositionId, DateOnly? LastHeldSession, int HeldSessions)
{
    public string? ExitReason { get; init; }
    public DateTimeOffset? LastExitQuoteAt { get; init; }
    public DateTimeOffset? LastConsumedBar { get; init; }
}
public sealed record SwingAutomationPosition(Guid Id, string Contract, string Status, int Quantity,
    decimal Entry, decimal Current, decimal Stop, decimal Target, decimal NetPnl, decimal Costs,
    DateTimeOffset Entered, DateTimeOffset? Exited, string? LiveStatus, string? LiveBroker, string? LiveError)
{
    public int RemainingQuantity { get; init; }
    public EntryConfidence? EntryConfidence { get; init; }
    public DateOnly? Expiry { get; init; }
    public decimal? Strike { get; init; }
    public decimal? Peak { get; init; }
    public decimal? AdverseLoss { get; init; }
    public decimal? AverageExit { get; init; }
}
public sealed record SwingAutomationView(SwingAutomationSnapshot State, IReadOnlyList<SwingAutomationPosition> Positions);
public interface ISwingAutomationReader
{
    Task<IReadOnlyList<SwingAutomationView>> ReadAllAsync(CancellationToken token);
    Task<SwingAutomationView> ReadAsync(string market, CancellationToken token);
}

public static class SwingAutomationPolicy
{
    public static readonly SwingReplayOptions Model = new();
    public static string DeskMarket(string market) => market switch
    { "NIFTY" => "nifty", "SENSEX" => "sensex", _ => throw new ArgumentException("Unsupported swing market.") };
    public static string LedgerMarket(string market) => "swing-" + DeskMarket(market);
    public static DateTimeOffset India(DateTimeOffset at) => at.ToOffset(TimeSpan.FromMinutes(330));
    public static bool Working(DateTimeOffset at)
    {
        var india = India(at);
        return india.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            india.TimeOfDay >= new TimeSpan(9, 15, 0) && india.TimeOfDay <= new TimeSpan(15, 45, 0);
    }
    public static bool ExchangeOpen(DateTimeOffset at) => Working(at) && India(at).TimeOfDay < new TimeSpan(15, 30, 0);
    public static bool Fresh(SwingExecutableQuote q, DateTimeOffset now) => q.SourceAt <= now &&
        now - q.SourceAt <= TimeSpan.FromSeconds(30) && q.Last > 0 && q.Bid > 0 && q.Ask >= q.Bid && q.BidSize > 0 && q.AskSize > 0;
    public static int DepthLimitedLots(int configuredLots, int lotSize, long bidSize, long askSize)
    {
        if (configuredLots <= 0 || lotSize <= 0 || bidSize <= 0 || askSize <= 0) return 0;
        var twoSidedLots = Math.Min(bidSize, askSize) / lotSize;
        return (int)Math.Min(configuredLots, twoSidedLots);
    }
    public static string? EntryBlock(SwingPendingSetup p, SwingExecutableQuote q, int quantity, DateTimeOffset now)
    {
        var india = India(now); var today = DateOnly.FromDateTime(india.DateTime);
        if (!ExchangeOpen(now) || india.TimeOfDay > new TimeSpan(15, 0, 0)) return "Outside swing entry window";
        if (!EligibleDate(p, today)) return "Waiting for eligible session";
        if (p.SessionClose.HasValue && (!DecisionWindow(p, now) || !DecisionWindow(p, q.SourceAt)))
            return "Session confirmation expired";
        if (!Fresh(q, now)) return "Waiting for fresh executable depth";
        if (quantity <= 0 || p.Contract.LotSize <= 0 || quantity % p.Contract.LotSize != 0 || q.AskSize < quantity || q.BidSize < quantity) return "Insufficient whole-lot depth";
        if (p.Reference is null || p.ReferenceAt is null) return "Opening reference missing";
        var plan = p.Contract.EntryPlan;
        if (p.Sessions > (plan?.MaximumPendingSessions ?? 1)) return "Pending expired";
        if (plan is not null && !SwingEntryAdmission.Allows(plan, p.Reference.Value, q.Ask)) return "Waiting below price ceiling";
        if (p.DecisionFloor is { } floor && q.Bid <= floor) return "Decision stop breached before entry";
        return null;
    }
    public static bool CurrentPlan(SwingScannerRow row) =>
        row.SpotForDouble is > 0 && row.EntryBoundary is > 0 && row.EntryPlan is { MaximumPendingSessions: 1 } &&
        row.SignalSpot > 0 && row.DailyRange > 0 && row.Right is "CE" or "PE";

    public static bool DecisionWindow(DateTimeOffset at) =>
        India(at).TimeOfDay >= new TimeSpan(9, 20, 0) && India(at).TimeOfDay <= new TimeSpan(9, 45, 0);

    public static bool DecisionWindow(SwingPendingSetup pending, DateTimeOffset at) =>
        pending.SessionClose is { } end ? SwingSessionPolicy.Fresh(end, at) : DecisionWindow(at);

    private static bool EligibleDate(SwingPendingSetup pending, DateOnly session) =>
        session < pending.Contract.Expiry && (pending.SessionClose is { } end
            ? pending.SignalDate == session && DateOnly.FromDateTime(India(end).DateTime) == session
                && pending.ReferenceAt == end && pending.Reference == pending.Contract.EntryReference
            : session > pending.SignalDate);

    public static string? MultiplierRejection(SwingPendingSetup p, decimal ask, decimal spot)
    {
        if (!CurrentPlan(p.Contract) || p.Reference is not > 0 || spot <= 0 || ask <= 0 ||
            p.LastSession is not { } session || !EligibleDate(p, session))
            return "Incomplete multiplier setup.";
        if (p.Contract.Right == "CE" ? spot <= p.Invalidation : spot >= p.Invalidation)
            return "The index broke the tested level.";
        if (p.Contract.Right == "CE" ? spot < p.Contract.EntryBoundary : spot > p.Contract.EntryBoundary)
            return "The index gave back more than half of the rejection move.";
        if (ask > p.Contract.EntryReference || !SwingEntryAdmission.Allows(p.Contract.EntryPlan!, p.Reference.Value, ask))
            return "Premium already extended beyond the entry ceiling.";
        if (ask < p.Contract.EntryReference * (1 - Model.StopFraction))
            return "Premium already below the setup's risk boundary.";
        // Evaluate the one locked pick, not the next (often costlier) strike.
        var row = p.Contract;
        var direction = row.Right == "CE" ? 1m : -1m;
        var range = row.DailyRange;
        var weeks = (row.Expiry.DayNumber - p.SignalDate.DayNumber) / 7d;
        if (direction * (row.Strike - row.SignalSpot) > range * (decimal)Math.Sqrt(weeks))
            return "Strike too far from the signal close for the available time.";
        var outOfMoney = direction * (row.Strike - spot);
        if (row.Expiry.DayNumber - session.DayNumber <= 14 && outOfMoney > 1.1m * range)
            return "Near-expiry strike moved out of reach.";
        if (outOfMoney > 0 && ask > .8m * range)
            return "Out-of-the-money premium too expensive relative to the daily range.";
        if (direction * (spot - p.Invalidation) < .2m * range)
            return "Too close to a break of the tested level.";
        if (direction * (row.SignalSpot - p.Invalidation) > range && direction * (spot - row.SignalSpot) >= 0)
            return "The rejection already exceeded a daily range without a pullback.";
        return null;
    }

    public static bool PendingInvalidated(SwingPendingSetup pending, IReadOnlyList<SwingDay> days) =>
        days.Any(d => d.Date > pending.SignalDate &&
            (pending.Contract.Right == "CE" ? d.Close <= pending.Invalidation : d.Close >= pending.Invalidation));
    public static string? ExitReason(decimal stop, decimal target, decimal bid, int sessions, DateOnly expiry, DateTimeOffset now)
    {
        if (!ExchangeOpen(now)) return null;
        if (bid <= stop) return "SwingStopLoss";
        if (bid >= target) return "SwingTarget";
        var india = India(now);
        if (DateOnly.FromDateTime(india.DateTime) >= expiry && india.TimeOfDay >= new TimeSpan(15, 20, 0)) return "SwingExpiryExit";
        if (sessions >= Model.MaximumSessions && india.TimeOfDay >= new TimeSpan(15, 20, 0)) return "SwingTimeExit";
        return null;
    }
    public static decimal Stop(decimal entry, decimal? decisionFloor) => Math.Max(entry * (1 - Model.StopFraction), decisionFloor ?? 0);
}
