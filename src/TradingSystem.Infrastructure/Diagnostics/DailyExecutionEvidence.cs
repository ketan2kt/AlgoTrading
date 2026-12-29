using System.Text.Json;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;

namespace TradingSystem.Infrastructure.Diagnostics;

internal static class DailyExecutionEvidence
{
    internal sealed record Observation(Guid SourceId, DateTimeOffset At, string Event,
        decimal? Fill, int? Quantity, decimal? PaperPrice = null, decimal? RequestedQuantity = null, string? Reason = null)
    {
        internal LiveClock? Clock { get; init; }
    }
    internal sealed record LiveClock(Guid IntentId, DateTimeOffset Paper, DateTimeOffset Send,
        DateTimeOffset Acknowledged, DateTimeOffset Observed);

    private static DateTimeOffset? Stamp(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var x) &&
        x.ValueKind == JsonValueKind.String && x.TryGetDateTimeOffset(out var at) ? at : null;

    private static LiveClock? ReadClock(JsonElement root, JsonElement d) =>
        d.ValueKind == JsonValueKind.Object && d.TryGetProperty("entryClock", out var clock) &&
        clock.ValueKind == JsonValueKind.Object && clock.TryGetProperty("full", out var full) &&
        full.ValueKind == JsonValueKind.True && root.TryGetProperty("intentId", out var id) &&
        id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var key) &&
        Stamp(clock, "paperAt") is { } paper && Stamp(clock, "beforeSendAt") is { } send &&
        Stamp(clock, "acknowledgedAt") is { } ack && Stamp(clock, "fillConfirmedAt") is { } fill &&
        paper <= send && send <= ack && ack <= fill ? new(key, paper, send, ack, fill) : null;

    internal static Observation? Parse(DateTimeOffset at, string outcome, string json)
    {
        var kind = outcome.StartsWith("LiveParityException:", StringComparison.Ordinal) ? "PolicySkip" :
            outcome.StartsWith("LiveParityMissed:", StringComparison.Ordinal) ? "Missed" :
            outcome.StartsWith("LiveEntryDecision:", StringComparison.Ordinal) ? "Discovery" : null;
        if (kind is null && !outcome.StartsWith("LiveExecution:", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (kind is not null && Guid.TryParseExact(outcome[(outcome.IndexOf(':')+1)..], "N", out var skipped) &&
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                return new(skipped, at, kind, null, null, Reason:reason.GetString());
            if (kind is not null) return null;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sourceIdCompact", out var id) || id.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(id.GetString(), out var source)) return null;
            root.TryGetProperty("details", out var d);
            decimal? Number(string name) => d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out var n) &&
                n.ValueKind == JsonValueKind.Number && n.TryGetDecimal(out var value) ? value : null;
            return new(source, at, outcome["LiveExecution:".Length..], Number("AverageFillPrice"),
                d.ValueKind == JsonValueKind.Object && d.TryGetProperty("FilledQuantity", out var q) &&
                q.ValueKind == JsonValueKind.Number && q.TryGetInt32(out var v) ? v : null,
                Number("paperPrice"), Number("paperQuantity")) { Clock = ReadClock(root, d) };
        }
        catch (JsonException) { return null; }
    }

    internal static EntryTimingReview? Timing(string? json, DateTimeOffset paper, IEnumerable<Observation> events,
        LiveExecutionIntent? intent)
    {
        static double? Ms(DateTimeOffset? start, DateTimeOffset? end) =>
            start.HasValue && end.HasValue && end.Value >= start.Value ? (end.Value - start.Value).TotalMilliseconds : null;
        // PostgreSQL stores microseconds while a .NET JSON timestamp can contain a seventh digit.
        static bool Same(DateTimeOffset x, DateTimeOffset y) => Math.Abs((x - y).Ticks) < 10;
        DateTimeOffset? signal = null, approval = null, close = null;
        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("entryClock", out var c) &&
                    Stamp(c, "paperAt") is { } when && Same(when, paper) &&
                    Stamp(c, "approvedAt") is { } a && Stamp(c, "signalAt") is { } s &&
                    s <= a && a <= when)
                {
                    signal = s;
                    approval = a;
                    paper = when;
                    close = Stamp(c, "candleClose");
                }
            }
            catch (JsonException) { /* old evidence has no reliable start clock */ }
        }
        var live = intent == null ? null : events.FirstOrDefault(e =>
            e.Event == "EntryFilledAndProtected" && e.SourceId == intent.SourceId && e.Quantity == intent.Quantity &&
            e.Clock is { } c && c.IntentId == intent.Id && Same(c.Paper, paper) && c.Observed <= e.At)?.Clock;
        if (signal == null && live == null) return null;
        return new(Ms(close, signal), Ms(signal, approval), Ms(approval, paper), Ms(signal, paper),
            Ms(live?.Paper, live?.Send), Ms(live?.Send, live?.Acknowledged), Ms(live?.Send, live?.Observed),
            Ms(approval, live?.Observed), Ms(signal, live?.Observed));
    }

    internal static DailyExecutionReview Review(DailyTradingTrade trade, LiveExecutionIntent? intent,
        IEnumerable<Observation> events, string? routeAtFill = null, DateTimeOffset? paperFillAt = null)
    {
        static double? Seconds(DateTimeOffset? from, DateTimeOffset? to) =>
            from.HasValue && to.HasValue && to >= from ? Math.Round((to.Value - from.Value).TotalSeconds, 1) : null;
        var entryDecision = EntryObservation(events);
        DailyExecutionReview Row(string finding, DateTimeOffset? at = null) =>
            new(trade.TradeId, trade.Market, trade.Symbol, intent?.Status ?? "No live intent", finding, at,
                Seconds(paperFillAt ?? (trade.SignalId.HasValue ? null : trade.OpenedAtUtc), intent?.CreatedAtUtc), Seconds(intent?.CreatedAtUtc, intent?.SubmittedAtUtc))
            { EntryRoute = intent is null ? null : (intent.SubmittedAtUtc.HasValue ?
                "Live intent created; broker submission recorded." : "Live intent created; submission not recorded.") +
                (entryDecision is null ? "" : $" Observed: {entryDecision.Reason}") };
        if (intent is null)
        {
            var latest = entryDecision;
            if (latest is not null) return Row($"Recorded {(latest.Event == "PolicySkip" ? "policy exclusion" : "discovery decision")}: {latest.Reason}", latest.At);
            return Row(routeAtFill ?? "No live intent recorded; not proof of an execution failure.", routeAtFill is null ? null : paperFillAt);
        }
        bool entry = false, exit = false;
        foreach (var e in events.OrderBy(x => x.At))
        {
            if (e.Event == "EntryFilledAndProtected")
            {
                if (e.Fill is not > 0 || e.Quantity is null) return Row("Entry fill evidence incomplete.", e.At);
                if (e.Quantity != intent.Quantity) return Row($"Entry filled {e.Quantity} of {intent.Quantity} requested.", e.At);
                if (e.Fill != trade.EntryPrice) return Row(FormattableString.Invariant($"Entry price differed: paper {trade.EntryPrice:0.00}, broker {e.Fill:0.00}."), e.At);
                entry = true;
            }
            else if (e.Event is "AddOnOutcome" or "PartialExitOutcome")
            {
                if (e.Quantity != e.RequestedQuantity)
                    return Row($"{e.Event}: broker filled {e.Quantity} of {e.RequestedQuantity} requested.", e.At);
                if (e.Fill is not > 0 || e.PaperPrice is not > 0)
                    return Row($"{e.Event}: comparable fill evidence is missing.", e.At);
                if (e.Fill != e.PaperPrice)
                    return Row(FormattableString.Invariant($"{e.Event}: paper {e.PaperPrice:0.00}, broker {e.Fill:0.00}."), e.At);
            }
            else if (e.Event is "ReconciliationRequired" or "FinalExitResidualProtected" or "BrokerStopFilledBeforePaperExit")
                return Row($"Execution event: {e.Event}.", e.At);
            else if (e.Event is "PaperExitFilled" or "PaperExitRecovered" or "BrokerStopFilled")
            {
                if (trade.ClosedAtUtc is null || e.Fill is not > 0) return Row("Final fill cannot be compared to a closed paper trade.", e.At);
                if (e.Fill != trade.ExitOrCurrentPrice) return Row(FormattableString.Invariant($"Final exit differed: paper {trade.ExitOrCurrentPrice:0.00}, broker {e.Fill:0.00}."), e.At);
                exit = true;
            }
        }
        if (intent.Status == "Rejected" && !entry) return Row("Live intent was created; recorded status: rejected before a confirmed entry fill.");
        if (!entry || trade.ClosedAtUtc.HasValue && !exit)
            return Row("Incomplete entry/exit evidence; inspect the intent status.");
        return Row("No difference found in recorded entry/final fill prices. Intermediate actions are not certified.");
    }

    internal static Observation? EntryObservation(IEnumerable<Observation> events) =>
        events.Where(e => e.Event is "Discovery" or "Missed" or "PolicySkip")
            .OrderBy(e => e.Reason == AutomaticLiveExecutionService.ExpiredObservation)
            .ThenByDescending(e => e.At).FirstOrDefault();
}
