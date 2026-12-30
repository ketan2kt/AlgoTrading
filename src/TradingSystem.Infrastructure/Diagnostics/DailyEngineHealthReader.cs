using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Diagnostics;

internal static class DailyEngineHealthReader
{
    internal sealed record Bucket(string EngineKey, string? Status, string? Phase, string? SqlState,
        string? ExceptionType, int Count, DateTimeOffset FirstAtUtc, DateTimeOffset LastAtUtc, long? MaxElapsedMs)
    {
        public string? ReviewedClose { get; init; }
        public string? VolumeStatus { get; init; }
    }

    // Replace the old coverage scan. Group in Postgres so neither full input snapshots
    // nor raw exception messages have to cross the wire. Legacy Nifty errors used
    // a type/code in the reason; other engines use direct or nested failure metadata.
    internal static IQueryable<Bucket> Query(TradingDbContext db, DateTimeOffset start, DateTimeOffset end,
        string[] markets) => db.Database.SqlQuery<Bucket>($$"""
        SELECT "EventType" AS "EngineKey", status AS "Status", phase AS "Phase",
            CASE WHEN status = 'Faulted' THEN coalesce(
              d #>> '{evidence,failure,sqlState}', d #>> '{evidence,sqlState}',
              substring(d->>'reason' from 'PostgresException/([A-Z0-9]{5})')) END AS "SqlState",
            CASE WHEN status = 'Faulted' THEN coalesce(
              d #>> '{evidence,failure,exceptionType}', d #>> '{evidence,exceptionType}',
              substring(d->>'reason' from '[(]([A-Za-z0-9.]+Exception)')) END AS "ExceptionType",
            count(*)::int AS "Count", min("OccurredAtUtc") AS "FirstAtUtc", max("OccurredAtUtc") AS "LastAtUtc",
            max(CASE WHEN status = 'SlowCycle' AND d #>> '{evidence,elapsedMs}' ~ '^[0-9]{1,12}$'
                     THEN (d #>> '{evidence,elapsedMs}')::bigint END) AS "MaxElapsedMs",
            CASE WHEN phase = 'SensexVolume' THEN d #>> '{evidence,previousMinute,Close}'
                 WHEN phase = 'ChartScan' THEN d #>> '{evidence,close}' END AS "ReviewedClose",
            CASE WHEN phase = 'SensexVolume' THEN d #>> '{evidence,previousMinute,Status}' END AS "VolumeStatus"
        FROM (
            SELECT "EventType", "OccurredAtUtc", "DetailsJson" AS d,
                "DetailsJson"->>'phase' AS phase, "DetailsJson"->>'status' AS status
            FROM trading.system_events
            WHERE "OccurredAtUtc" >= {{start}} AND "OccurredAtUtc" < {{end}}
              AND "EventType" LIKE 'EngineEvidence.%'
              AND split_part("EventType", '.', 2) = ANY({{markets}})
        ) AS events
        GROUP BY 1, 2, 3, 4, 5, 10, 11,
            CASE WHEN phase = 'ChartScan' THEN date_trunc('minute', "OccurredAtUtc") END
        """);

    internal static DailyEngineHealth Build(string market, IReadOnlyList<Bucket> buckets,
        IReadOnlyList<DailyTradingDecision> decisions, string? warning)
    {
        var prefix = $"EngineEvidence.{market}.";
        var records = buckets.Where(b => b.EngineKey.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (!records.Any(b => b.EngineKey == prefix + "regular" && !string.IsNullOrWhiteSpace(b.Status)))
            warning ??= "No regular engine status recorded.";
        var issues = new List<DailyEngineIssue>();
        // One observation per affected close. A late successful pass supersedes
        // its wait, not another minute's failure. Include pre-upgrade receipts.
        var chartMinutes = new Dictionary<DateTimeOffset, string>();
        foreach (var d in decisions.Where(d => d.Market.Equals(market, StringComparison.OrdinalIgnoreCase)))
        {
            if (market == "sensex" && d.Outcome == "DecisionSnapshot:v2" &&
                d.EvidenceJson.Contains("Sensex price-only context:", StringComparison.Ordinal))
                chartMinutes.TryAdd(d.CandleTimeUtc.AddMinutes(1), "ChartFuturesPending");
            if (market == "nifty" && d.Outcome == "NoSignal" && d.Regime == "LowVolatilityCompression" &&
                d.EvidenceJson.Contains("A complete current session and trading permission are required.", StringComparison.Ordinal))
                chartMinutes.TryAdd(d.CandleTimeUtc, "ChartRegimeBlocked");
        }
        foreach (var b in records.Where(b => b.Phase == "ChartScan").OrderBy(b => b.FirstAtUtc))
            if (b.Status is "ChartFuturesPending" or "ChartFuturesRecovered" or "ChartRegimeBlocked" or "ChartInputsIncomplete")
            {
                // Buffered receipts can cross the minute boundary or arrive
                // out of order. Only a complete pass can resolve a partial one.
                var at = DateTimeOffset.TryParse(b.ReviewedClose, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var recorded) && recorded.Ticks % TimeSpan.TicksPerMinute == 0
                    ? recorded : b.FirstAtUtc.AddTicks(-(b.FirstAtUtc.Ticks % TimeSpan.TicksPerMinute));
                if (chartMinutes.GetValueOrDefault(at) != "ChartFuturesRecovered")
                    chartMinutes[at] = b.Status;
            }
        // Only annotate an actual unresolved scan for this exact close.
        // A history correction must never undo a successful same-minute recovery.
        if (market == "sensex")
            foreach (var b in records.Where(b => b.Phase == "SensexVolume"))
                if (DateTimeOffset.TryParse(b.ReviewedClose, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var close) &&
                    chartMinutes.GetValueOrDefault(close) == "ChartFuturesPending")
                    chartMinutes[close] = b.VolumeStatus switch
                    {
                        "Zero" => "ChartFuturesZeroVolume",
                        "Positive" => "ChartFuturesLateVolume",
                        "Disagreement" => "ChartFuturesDisagreement",
                        _ => "ChartFuturesPending"
                    };
        foreach (var group in chartMinutes.Where(p => p.Key.ToOffset(TimeSpan.FromHours(5.5)).TimeOfDay >=
                     new TimeSpan(9,31,0)).GroupBy(p => p.Value))
            issues.Add(new("regular", "ChartScan", group.Key, Description(group.Key)!, group.Count(),
                group.Min(p => p.Key), group.Max(p => p.Key), "Candle close", null));
        foreach (var b in records)
        {
            if (b.Phase == "ChartScan" && b.Status is "ChartFuturesPending" or "ChartFuturesRecovered" or
                "ChartRegimeBlocked" or "ChartInputsIncomplete") continue;
            var code = b.Status == "Faulted" ? FaultCode(b) : b.Status;
            if (Description(code) is not { } description) continue;
            issues.Add(new(b.EngineKey[prefix.Length..], b.Phase ?? "Unknown", code!, description,
                b.Count, b.FirstAtUtc, b.LastAtUtc, "Engine", b.MaxElapsedMs));
        }

        // Some blocks (notably Sensex quote expiry) exist only in audits.
        // EntryStage is the mirror of a strategy evaluation, not a second failure.
        var engineCodes = issues.Where(i => i.Engine == "regular").Select(i => i.Code).ToHashSet();
        var audits = decisions.Where(d => d.Market.Replace("-", "", StringComparison.Ordinal)
                .Equals(market.Replace("-", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
            .Select(d => (Code: DecisionCode(d), d.CandleTimeUtc))
            .Where(d => !engineCodes.Contains(d.Code) && Description(d.Code) is not null)
            .Distinct().GroupBy(d => d.Code);
        foreach (var group in audits)
            issues.Add(new("regular", "Entry", group.Key, Description(group.Key)!, group.Count(),
                group.Min(d => d.CandleTimeUtc), group.Max(d => d.CandleTimeUtc), "Decision candle", null));

        return new(market, warning, issues.OrderBy(i => i.FirstAtUtc).ThenBy(i => i.Code, StringComparer.Ordinal).ToArray());
    }

    private static string DecisionCode(DailyTradingDecision decision)
    {
        var code = decision.Outcome.StartsWith("EntryStage:", StringComparison.Ordinal)
            ? decision.Outcome["EntryStage:".Length..] : decision.Outcome;
        if (code == "OptionUnavailable") return "OptionUniverseUnavailable";
        // OpportunityExpired also covers an ordinary move out of the approved
        // price area. Only classify explicit evidence of a processing delay.
        if (code == "OpportunityExpired" && decision.EvidenceJson.Contains(
            "deadline passed during input persistence", StringComparison.OrdinalIgnoreCase))
            return "PersistenceDeadline";
        if (code == "EntryRevalidationRejected")
        {
            if (decision.EvidenceJson.Contains("opportunity expired before submission", StringComparison.OrdinalIgnoreCase))
                return "SubmissionDeadline";
            if (decision.EvidenceJson.Contains("option quote expired", StringComparison.OrdinalIgnoreCase))
                return "EntryQuoteExpired";
            if (decision.EvidenceJson.Contains("provider changed", StringComparison.OrdinalIgnoreCase))
                return "ProviderChanged";
        }
        return code;
    }

    private static string FaultCode(Bucket b) => b.SqlState switch
    {
        "53300" => "53300",
        "22001" => "22001",
        { Length: > 0 } => "DatabaseError",
        _ => b.ExceptionType?.Split('.').Last() switch
        {
            "TimeoutException" => "Timeout",
            "OperationCanceledException" or "TaskCanceledException" => "Interrupted",
            "GrowwApiException" or "UpstoxApiException" or "HttpRequestException" => "ProviderError",
            "DbUpdateConcurrencyException" or "DbUpdateException" or "PostgresException" or "NpgsqlException" => "DatabaseError",
            _ => "Faulted"
        }
    };

    private static string? Description(string? code) => code switch
    {
        "22001" => "Database rejected an oversized value",
        "53300" => "Database connection limit reached",
        "DatabaseError" => "Database operation failed",
        "Faulted" => "Engine operation failed",
        "Timeout" => "Processing timed out",
        "Interrupted" => "Operation cancelled before completion",
        "SlowCycle" => "Trading cycle took at least 5 seconds",
        "ProviderError" => "Provider request failed",
        "ProviderChanged" => "Price source changed before entry",
        "ProtectionDegraded" => "Entries paused while position management recovered",
        "PositionUnmonitored" => "Open position could not be monitored",
        "ReconciliationRequired" => "Position reconciliation required",
        "EntryDeadlineExpired" => "Entry processing missed the deadline",
        "PersistenceDeadline" => "Entry deadline passed while saving data",
        "SubmissionDeadline" => "Entry deadline passed before submission",
        "EntryQuoteTimeout" => "Option quote timed out",
        "EntryQuoteExpired" => "Quote expired before entry",
        "DataStale" => "Market data was stale",
        "DataIncomplete" => "Market data was incomplete",
        "ConfirmationUnavailable" => "Confirmation data unavailable",
        "FuturesParticipationUnavailable" => "No recent futures participation to confirm entry",
        "OptionOpenInterestUnavailable" => "Option open interest unavailable",
        "OptionQuoteUnavailable" => "Option quote unavailable",
        "InstrumentUnavailable" or "OptionUniverseUnavailable" => "Instrument data unavailable",
        "CandleUnavailable" => "Candle unavailable",
        "ChartRegimeBlocked" => "Market regime blocked the independent chart scan",
        "ChartInputsIncomplete" => "Chart scan incomplete: check closed minutes and indicators",
        "ChartFuturesPending" => "Same-minute futures VWAP unavailable; full chart scan not confirmed",
        "ChartFuturesZeroVolume" => "Later futures history reported zero volume; volume strategies could not run",
        "ChartFuturesLateVolume" => "Positive volume found in later history; full scan not confirmed at the close",
        "ChartFuturesDisagreement" => "Brokers reported different futures volumes for the same minute",
        "ChartFuturesRecovered" => "Delayed futures recovered: all 12 chart strategies scanned",
        _ => null
    };
}
