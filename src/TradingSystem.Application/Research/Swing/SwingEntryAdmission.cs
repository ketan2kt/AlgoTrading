namespace TradingSystem.Application.Research.Swing;

public sealed record SwingEntryPlan(int MaximumPendingSessions, decimal MaximumPremiumRise,
    TimeOnly LastEntryTime, string Basis, bool PreserveDecisionStop);
public sealed record SwingEntryReceipt(DateTimeOffset ReferenceAt, decimal ReferencePremium,
    decimal MaximumQuotedPremium, int EntrySessionOrdinal, decimal? DecisionStopFloor = null);

// Shared advisory admission policy; not an order service. The reference is captured once,
// never reset to a later expensive quote. Targets use actual entry; Bank's decision stop
// is an additional floor, never permission to widen its actual-entry hard stop.
public static class SwingEntryAdmission
{
    public static SwingEntryPlan? PlanFor(string market) => market is "BANKNIFTY" or "SENSEX"
        ? new(3, .02m, new(15, 0),
            "First traded next-session premium, observed by 09:45 IST, plus 2% quoted-price headroom. " +
            "Execution friction and fees are additional costs, not a reset of this market-price reference. " +
            "Keep the same contract for up to three supplied sessions; cancel after a completed daily invalidation. " +
            "Bank Nifty also preserves the stop floor from the first timely decision quote; a cheaper fill cannot lower it. " +
            "No order permission; current executable depth still requires verification.", market == "BANKNIFTY") : null;

    public static decimal MaximumQuotedPremium(SwingEntryPlan plan, decimal referencePremium)
    {
        if (referencePremium <= 0 || plan.MaximumPendingSessions < 1 || plan.MaximumPremiumRise < 0)
            throw new ArgumentException("Invalid pending entry plan.");
        return referencePremium * (1 + plan.MaximumPremiumRise);
    }

    public static bool Allows(SwingEntryPlan plan, decimal referencePremium, decimal observedPremium)
    {
        if (observedPremium <= 0) throw new ArgumentException("Invalid entry observation.");
        return observedPremium <= MaximumQuotedPremium(plan, referencePremium);
    }

    public static bool Invalidated(SwingSignal signal, decimal completedClose) => signal.Right == "CE"
        ? completedClose <= signal.Invalidation : completedClose >= signal.Invalidation;
}
