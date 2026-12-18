using TradingSystem.Application.Execution;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Infrastructure.MarketData;

internal sealed record SensexOptionCheck(string State, int? Atm = null, string? Leg = null,
    int? Votes = null, int? Core = null)
{
    public string? Cause { get; init; }
    public DateTimeOffset? BlockedMinuteEndUtc { get; init; }
    public int? Samples { get; init; }
    public int? ClassifiedPercent { get; init; }
    public int? IdentifiedSizePercent { get; init; }
}

internal sealed partial class WorkspaceFuturesPressureCache
{
    // Never put option counters into either futures series. The transport
    // explicitly owns up to ten keys and removes them on rotation/reset.
    private readonly Dictionary<string, (SensexPressureLeg Leg, Series Data)> optionSeries = new(StringComparer.Ordinal);
    private WorkspaceIndexQuote? latestSensex, priorSensex, latestGrowwSensex, priorGrowwSensex;

    internal void SensexSpot(WorkspaceIndexQuote quote)
    {
        if (quote.Market != "sensex" || quote.Price is <= 0 or >= 1_000_000 ||
            quote.SourceAtUtc > quote.ReceivedAtUtc || quote.ReceivedAtUtc - quote.SourceAtUtc > TimeSpan.FromSeconds(4) ||
            quote.SourceAtUtc.ToUnixTimeSeconds() / 60 != quote.ReceivedAtUtc.ToUnixTimeSeconds() / 60 ||
            !InSession(quote.SourceAtUtc)) return;
        lock (gate)
        {
            var backup = quote.Provider == "Groww";
            ref var current = ref (backup ? ref latestGrowwSensex : ref latestSensex);
            if (current != null)
            {
                if (current.SourceAtUtc >= quote.SourceAtUtc) return;
                if (current.SourceAtUtc.ToUnixTimeSeconds() / 60 != quote.SourceAtUtc.ToUnixTimeSeconds() / 60)
                {
                    if (backup) priorGrowwSensex = current;
                    else priorSensex = current;
                }
            }
            current = quote;
        }
    }

    internal int? SubscriptionAtm(DateTimeOffset now)
    {
        int? Atm(WorkspaceIndexQuote? spot) =>
            spot != null && spot.ReceivedAtUtc <= now && now - spot.SourceAtUtc <= TimeSpan.FromSeconds(4)
                ? SensexPressureChain.Atm(spot.Price) : null;
        lock (gate)
            return Atm(latestSensex) ?? Atm(latestGrowwSensex);
    }

    internal void StartLeg(SensexPressureLeg leg)
    {
        lock (gate)
        {
            // The watchdog already withdrew invalid depth. A resubscription to the
            // same contract must keep the previous counter and completed minutes.
            var date = clock.GetUtcNow().ToOffset(India).Date;
            if (optionSeries.TryGetValue(leg.Key, out var current) &&
                current.Leg == leg && current.Data.Date == date) return;
            optionSeries[leg.Key] = (leg, new Series(leg.Label, date, "Upstox"));
        }
    }

    internal void StopLeg(SensexPressureLeg leg)
    {
        lock (gate)
            if (optionSeries.TryGetValue(leg.Key, out var current) && current.Leg == leg)
                optionSeries.Remove(leg.Key);
    }

    internal void RenewLeg(SensexPressureLeg leg, DateTimeOffset at)
    {
        lock (gate)
            if (optionSeries.TryGetValue(leg.Key, out var current) && current.Leg == leg)
                current.Data.WithdrawDepth(at, "DepthRenewal");
    }

    // Use the final pre-close mark, not an ATM calculated from the next
    // candle. Every leg must independently pass the futures quality checks.
    private PressureWindow? ConfirmedOptions(DateTimeOffset end, out SensexOptionCheck? check)
    {
        WorkspaceIndexQuote? ClosingMark(WorkspaceIndexQuote? current, WorkspaceIndexQuote? prior)
        {
            var mark = current?.SourceAtUtc < end ? current : prior;
            return mark != null && mark.ReceivedAtUtc < end && end - mark.SourceAtUtc <= TimeSpan.FromSeconds(4)
                ? mark : null;
        }
        // Choose the strike once, before looking at leg quality or direction.
        var mark = ClosingMark(latestSensex, priorSensex) ?? ClosingMark(latestGrowwSensex, priorGrowwSensex);
        check = new("MissingClosingSpot");
        if (mark == null) return null;
        var atm = SensexPressureChain.Atm(mark.Price);
        check = new("MissingPair", atm);
        var rows = new PressureWindow[6];
        var expiry = default(DateOnly);
        var lot = 0;
        foreach (var (leg, data) in optionSeries.Values)
        {
            var distance = leg.Strike - atm;
            if (Math.Abs(distance) > 100 || distance % 100 != 0) continue;
            var slot = (1 + distance / 100) * 2 + (leg.IsPut ? 1 : 0);
            if (rows[slot] != null || leg.Lot <= 0 || lot != 0 && (leg.Expiry != expiry || leg.Lot != lot) ||
                leg.Expiry < DateOnly.FromDateTime(end.ToOffset(India).Date)) return null;
            lot = leg.Lot;
            expiry = leg.Expiry;
            var row = data.Closed(end, "Upstox");
            if (row == null || !row.QualifiedAt(end) || row.Flips >= 3)
            {
                var health = data.Inspect(end);
                var state = row?.Flips >= 3 ? "UnstableLeg" : health.Detail ?? health.State;
                // Report the first broken link looking back from the close.
                // An earlier minute need not itself have five preceding bars.
                var failed = end;
                for (var i = 1; i < 5 && health.State == "NeedsFiveMinutes"; i++)
                {
                    failed = end.AddMinutes(-i);
                    health = data.Inspect(failed);
                }
                check = new(state, atm, data.Contract)
                {
                    BlockedMinuteEndUtc = failed, Samples = health.Samples,
                    ClassifiedPercent = health.ClassifiedPercent, IdentifiedSizePercent = health.IdentifiedSizePercent,
                    Cause = state == "NeedsFiveMinutes" ? health.Detail ?? health.State : state
                };
                return null;
            }
            // Buying puts implies negative underlying pressure. Reverse
            // their percentages, never their actual contract book or size.
            rows[slot] = !leg.IsPut ? row : row with
            {
                Buy = 100 - row.Buy, PreviousBuy = 100 - row.PreviousBuy,
                FiveMinuteBuy = 100 - row.FiveMinuteBuy, FifteenMinuteBuy = 100 - row.FifteenMinuteBuy
            };
        }
        if (rows.Any(r => r == null)) return null;

        // Equal strike weights; a single busy print cannot outvote a
        // conflicting pair. Require directional strength on BOTH sides.
        check = new("OptionsDisagree", atm);
        var direction = rows.All(r => r.Buy >= 50) ? 1 : rows.All(r => r.Buy <= 50) ? -1 : 0;
        if (direction == 0) return null;
        for (var side = 0; side < 2; side++)
        {
            var strong = 0;
            for (var i = side; i < 6; i += 2)
                if ((rows[i].Buy - 50) * direction >= 10) strong++;
            if (strong < 2) return null;
        }
        var sum = rows.Sum(r => r.Buy!.Value);
        if ((sum - 300) * direction < 60) return null;
        PeerTurnVolumeCache.MissingBar? missing = null;
        var votes = leaders?.SensexVotes(end, direction, out missing);
        if (votes == null)
        {
            check = new("MissingStockBars", atm, missing?.Symbol)
                { Cause = missing?.Cause, BlockedMinuteEndUtc = missing?.EndUtc };
            return null;
        }
        var confirmed = votes.Value.Votes >= 7 && votes.Value.Core >= 2;
        check = new(confirmed ? "Ready" : "StocksDisagree", atm, Votes: votes.Value.Votes, Core: votes.Value.Core);
        if (!confirmed) return null;

        // Use the weakest quality, not summed counts. Never overstate
        // directional strength by rounding an average away from neutral.
        static int Mean(int sum) => 50 + (sum - 300) / 6;
        var label = FormattableString.Invariant($"SENSEX options {expiry:yyyy-MM-dd} {atm} ±100 CE/PE + stocks");
        return new("Upstox", label, end, rows.Min(r => r.LastUtc), Mean(sum),
            Mean(rows.Sum(r => r.PreviousBuy!.Value)), Mean(rows.Sum(r => r.FiveMinuteBuy!.Value)),
            rows.All(r => r.FifteenMinuteBuy.HasValue) ? Mean(rows.Sum(r => r.FifteenMinuteBuy!.Value)) : null,
            rows.Min(r => r.Samples), rows.Min(r => r.CoveragePercent), rows.Max(r => r.Flips),
            rows.All(r => r.Confidence == "High") ? "High" : "Medium");
    }
}
