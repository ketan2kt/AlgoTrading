using TradingSystem.Application.Strategies;
using TradingSystem.Domain.Trading;

namespace TradingSystem.Application.Execution;

// Pressure is timing evidence, never a standalone signal. The selectors still
// own strategy eligibility and the final order path still owns every risk check.
public static class FuturesPressureEntryPolicy
{
    public const string Version = "futures-pressure-timing-v1";
    public static readonly TimeSpan Validity = TimeSpan.FromSeconds(12);

    private static bool Trusted(string market, PressureWindow? frame, DateTimeOffset end) =>
        frame is { Flips: >= 0 and < 3 } && frame.QualifiedAt(end) &&
        market is "nifty" or "bank-nifty" or "sensex" && frame.Market == market;

    public static EarlyContinuationDecision? Turn(string market, IReadOnlyList<StrategyPriceBar> bars,
        PressureWindow? frame, decimal vwap = 0)
    {
        if (bars.Count < 12 || frame == null || !Trusted(market, frame, bars[^1].OpenTimeUtc.AddMinutes(1)))
            return null;
        var opinion = PressureShadowPolicy.Evaluate(bars, frame.EndUtc, null, frame);
        if (opinion is not { Action: "Early", Side: { } side }) return null;
        var turn = EarlyContinuationEntryPolicy.EvaluateReclaim(bars, vwap, side);
        return turn.Direction == side ? turn with { Reasons = [..turn.Reasons, Describe(frame)] } : null;
    }

    public static string? DelayReason(EntryOpportunity? intent, IReadOnlyList<StrategyPriceBar> bars,
        PressureWindow? frame)
    {
        if (intent is not { Playbook: EntryOpportunityPlaybook.Continuation or EntryOpportunityPlaybook.RangeEscape,
            PressureTrigger: null, RetestPattern: null } || frame == null ||
            !Trusted(intent.Market, frame, intent.PatternAtUtc)) return null;
        var opinion = PressureShadowPolicy.Evaluate(bars, intent.PatternAtUtc, intent.Direction, frame);
        // No veto for pressure alone or for confirmed retests. Require price
        // rejection or a break that surrendered most of its move.
        if (opinion.Action != "Wait") return null;
        return $"{Describe(frame)} {opinion.Reason}: weak acceptance at the attempted break. Re-evaluate next candle.";
    }

    private static string Describe(PressureWindow frame) =>
        $"{Version}: {frame.Provider} {frame.Contract} buy {frame.PreviousBuy}% to {frame.Buy}%, 5m {frame.FiveMinuteBuy}%, " +
        $"15m {frame.FifteenMinuteBuy?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"}%, " +
        $"{frame.CoveragePercent}% classified.";

    internal static EntryOpportunity Bind(EntryOpportunity intent, PressureWindow frame, StrategyPriceBar pullback)
    {
        var body = (pullback.Open + pullback.Close) / 2m;
        var range = (pullback.High + pullback.Low) / 2m;
        var deadline = frame.EndUtc + Validity;
        return intent with { PressureTrigger = frame,
            AcceptanceLevel = intent.Direction == Direction.Buy ? Math.Max(body, range) : Math.Min(body, range),
            ExpiresAtUtc = intent.ExpiresAtUtc < deadline ? intent.ExpiresAtUtc : deadline };
    }

    public static bool StillConfirmed(EntryOpportunity? intent, PressureWindow? latest, DateTimeOffset now)
    {
        if (intent?.PressureTrigger is not { } original) return true;
        return now >= intent.PatternAtUtc && now <= intent.ExpiresAtUtc && now - original.EndUtc <= Validity &&
            Trusted(intent.Market, original, intent.PatternAtUtc) && latest == original;
    }
}
