using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

public static class PaperProtectiveStopPolicy
{
    public const decimal NiftyMinimumPeakGainLockFraction = .70m;
    public const decimal EarlyLockTriggerR = .25m;

    // For long intraday options only. Before the normal lock, retain half
    // the move only if that leaves at least another round trip of headroom
    // above the fee floor. Never move a stop down or round into the peak.
    public static decimal ProtectEarlyGain(decimal entry, decimal initialRisk,
        decimal favourable, decimal prior, int costQuantity, int protectionQuantity,
        string exchangeCode, decimal tickSize)
    {
        var gain = favourable - entry;
        if (initialRisk <= 0 || gain < initialRisk * EarlyLockTriggerR) return prior;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tickSize);
        var candidate = decimal.Floor((entry + gain / 2m) / tickSize) * tickSize;
        if (candidate <= Math.Max(prior, entry) || candidate >= favourable) return prior;
        var charges = PaperTradingCostModel.CalculateOptionCharges([
            new(PaperOptionTransactionSide.Buy, entry, costQuantity),
            new(PaperOptionTransactionSide.Sell, candidate, costQuantity)
        ], exchangeCode).Total;
        var floor = ProtectNetProfit(Direction.Buy, entry, entry, protectionQuantity, charges, tickSize);
        return candidate - entry >= 2m * (floor - entry) ? candidate : prior;
    }

    // Report the protection actually established, not simply whether a stop is
    // above entry: an above-entry stop may only cover transaction costs.
    public static string ProtectionStage(Direction direction, decimal entry,
        decimal initialStop, decimal effectiveStop, decimal netBreakEvenStop,
        bool distanceTrailActive)
    {
        var sign = direction == Direction.Buy ? 1m : -1m;
        if ((effectiveStop - initialStop) * sign <= 0m) return "InitialRisk";
        if ((effectiveStop - entry) * sign < 0m) return "RiskReduced";
        if ((effectiveStop - netBreakEvenStop) * sign <= 0m) return "BreakEven";
        return distanceTrailActive ? "Trailing" : "ProfitLocked";
    }
    public static decimal ExecutableTrail(Direction direction, decimal proposed, decimal prior, decimal tick)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tick);
        return direction == Direction.Buy ? Math.Max(Math.Ceiling(prior / tick), Math.Floor(proposed / tick)) * tick :
            Math.Min(Math.Floor(prior / tick), Math.Ceiling(proposed / tick)) * tick;
    }
    // Shared premium protection calculation for production and offline replay.
    // The caller supplies the favourable mark observed as-of this decision;
    // neither path may substitute a later high or a non-executable peak.
    public static decimal CalculateNetProtected(Direction direction, decimal entry,
        decimal initialStop, decimal favourable, ProfessionalExitPlan plan,
        bool breakEvenEnabled, bool trailingEnabled, int costQuantity,
        int protectionQuantity, string exchangeCode, bool differentiatedRunner = false,
        decimal minimumPeakGainLockFraction = 0m, decimal tickSize = .05m)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(costQuantity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(protectionQuantity);
        if (!breakEvenEnabled && !trailingEnabled) return initialStop;
        var stop = Calculate(direction, entry, initialStop, favourable,
            breakEvenEnabled ? plan.BreakEvenTriggerR : decimal.MaxValue,
            trailingEnabled ? plan.TrailDistanceR : decimal.MaxValue,
            plan.ProfitLockTriggerR, plan.ProfitLockR, differentiatedRunner, minimumPeakGainLockFraction);
        var risk = Math.Abs(entry - initialStop);
        if (risk <= 0m) throw new ArgumentOutOfRangeException(nameof(initialStop));
        var favourableMove = direction == Direction.Buy ? favourable - entry :
            entry - favourable;
        if (trailingEnabled && direction == Direction.Buy && favourableMove < risk * plan.ProfitLockTriggerR)
            stop = ProtectEarlyGain(entry, risk, favourable, stop, costQuantity, protectionQuantity,
                exchangeCode, tickSize);
        if (favourableMove < risk * plan.BreakEvenTriggerR ||
            !breakEvenEnabled && favourableMove < risk * plan.ProfitLockTriggerR) return stop;
        var charges = PaperTradingCostModel.CalculateOptionCharges([
            new(direction == Direction.Buy ? PaperOptionTransactionSide.Buy :
                PaperOptionTransactionSide.Sell, entry, costQuantity),
            new(direction == Direction.Buy ? PaperOptionTransactionSide.Sell :
                PaperOptionTransactionSide.Buy, Math.Max(.05m, stop),
                costQuantity)
        ], exchangeCode).Total;
        return ProtectNetProfit(direction, entry, stop, protectionQuantity,
            charges, tickSize);
    }

    public static decimal ProtectNetProfit(Direction direction, decimal entry,
        decimal existingStop, int quantity, decimal estimatedCosts, decimal tickSize = .05m)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        if (estimatedCosts < 0m || tickSize <= 0m)
            throw new ArgumentOutOfRangeException(nameof(estimatedCosts));
        var costDistance = decimal.Ceiling((estimatedCosts / quantity + tickSize) / tickSize) * tickSize;
        var protectedStop = direction == Direction.Buy
            ? entry + costDistance : entry - costDistance;
        return direction == Direction.Buy
            ? Math.Max(existingStop, protectedStop)
            : Math.Min(existingStop, protectedStop);
    }

    public static decimal ProtectReversalProfit(Direction direction, decimal entry,
        decimal currentPrice, decimal existingStop, decimal lockFraction)
    {
        if (lockFraction is <= 0 or >= 1) throw new ArgumentOutOfRangeException(nameof(lockFraction));
        var favourableMove = direction == Direction.Buy ? currentPrice - entry : entry - currentPrice;
        if (favourableMove <= 0) return existingStop;
        var protectedStop = direction == Direction.Buy
            ? entry + favourableMove * lockFraction
            : entry - favourableMove * lockFraction;
        return direction == Direction.Buy
            ? Math.Max(existingStop, protectedStop)
            : Math.Min(existingStop, protectedStop);
    }

    public static decimal Calculate(Direction direction, decimal entry, decimal initialStop,
        decimal highWater, decimal breakEvenTriggerR, decimal trailingDistanceR,
        decimal profitLockTriggerR = decimal.MaxValue, decimal profitLockR = 0m,
        bool differentiatedRunner = false, decimal minimumPeakGainLockFraction = 0m)
    {
        var risk = Math.Abs(entry - initialStop);
        if (risk <= 0) throw new ArgumentOutOfRangeException(nameof(initialStop));
        if (profitLockR < 0 || profitLockR >= profitLockTriggerR)
            throw new ArgumentOutOfRangeException(nameof(profitLockR),
                "Profit lock must be non-negative and below its trigger.");
        if (minimumPeakGainLockFraction is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(minimumPeakGainLockFraction));
        decimal LockFraction(decimal peakR) => Math.Max(minimumPeakGainLockFraction,
            differentiatedRunner ? DifferentiatedRunnerPolicy.PeakGainLockFraction : PeakProfitLockFraction(peakR));
        var breakEven = breakEvenTriggerR != decimal.MaxValue;
        var trail = !differentiatedRunner && breakEven && trailingDistanceR != decimal.MaxValue;
        if (direction == Direction.Buy)
        {
            var result = initialStop;
            if (breakEven && highWater >= entry + risk * breakEvenTriggerR) result = Math.Max(result, entry);
            if (profitLockTriggerR != decimal.MaxValue &&
                highWater >= entry + risk * profitLockTriggerR)
                result = Math.Max(result, entry + Math.Max(risk * profitLockR,
                    (highWater - entry) * LockFraction((highWater - entry) / risk)));
            if (trail && highWater >= entry + risk * (breakEvenTriggerR + trailingDistanceR))
                result = Math.Max(result, highWater - risk * trailingDistanceR);
            return result;
        }
        var resultForShort = initialStop;
        if (breakEven && highWater <= entry - risk * breakEvenTriggerR) resultForShort = Math.Min(resultForShort, entry);
        if (profitLockTriggerR != decimal.MaxValue &&
            highWater <= entry - risk * profitLockTriggerR)
            resultForShort = Math.Min(resultForShort, entry - Math.Max(risk * profitLockR,
                (entry - highWater) * LockFraction((entry - highWater) / risk)));
        if (trail && highWater <= entry - risk * (breakEvenTriggerR + trailingDistanceR))
            resultForShort = Math.Min(resultForShort, highWater + risk * trailingDistanceR);
        return resultForShort;
    }

    // Protect near-1R winners before a confirmed reversal while preserving room for
    // early pullbacks. The same premium-based policy applies to both indices.
    public static decimal PeakProfitLockFraction(decimal peakR) => peakR switch
    {
        >= 2.5m => .75m,
        >= 1.5m => .70m,
        >= .90m => .65m,
        _ => .50m
    };
}
