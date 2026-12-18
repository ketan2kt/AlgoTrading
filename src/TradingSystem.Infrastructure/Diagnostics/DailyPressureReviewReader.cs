using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Diagnostics;

internal static class DailyPressureReviewReader
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private sealed record Envelope(PressureObservation? Evidence);
    private sealed record Payload(IReadOnlyList<GrowwOptionStrike>? SelectedStrikes);

    internal static async Task<IReadOnlyList<DailyPressureReview>> ReadAsync(TradingDbContext db,
        string[] markets, DateTimeOffset start, DateTimeOffset end,
        IReadOnlyList<DailyTradingTrade> trades, CancellationToken token)
    {
        var keys = markets.Select(m => $"EngineEvidence.{m}.pressure").ToArray();
        var records = await db.SystemEvents.AsNoTracking().Where(e => keys.Contains(e.EventType) &&
            e.OccurredAtUtc >= start && e.OccurredAtUtc < end)
            .OrderBy(e => e.OccurredAtUtc).Select(e => new { e.EventType, e.DetailsJson }).ToListAsync(token);
        var observations = new List<PressureObservation>();
        foreach (var record in records)
        {
            if (record.DetailsJson == null) continue;
            try
            {
                if (JsonSerializer.Deserialize<Envelope>(record.DetailsJson, Web)?.Evidence is
                    { Version: 1, Opinion: not null } row && row.EndUtc >= start && row.EndUtc < end &&
                    row.SeenUtc >= row.EndUtc && row.SeenUtc < row.EndUtc.AddMinutes(1) &&
                    record.EventType == $"EngineEvidence.{row.Market}.pressure") observations.Add(row);
            }
            catch (JsonException) { /* malformed events cannot be matched */ }
        }
        if (observations.Count == 0) return [];
        var result = new List<DailyPressureReview>();
        foreach (var market in markets)
        {
            var rows = observations.Where(o => o.Market == market).ToArray();
            var scans = rows.Where(r => !r.EntryId.HasValue && !r.FeedOnly)
                .OrderBy(r => r.SeenUtc).DistinctBy(r => r.EndUtc).ToArray();
            var ledger = trades.Where(t => IsRegularTrade(t) &&
                string.Equals(t.Market.Replace("-", "", StringComparison.Ordinal),
                    market.Replace("-", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
                .OrderBy(t => t.OpenedAtUtc).ToArray();
            var turns = scans.Where(s => s.Selected == null && s.Opinion.Action == "Early" &&
                s.Opinion.Side != null && Rated(s)).ToArray();
            var trials = turns.Length == 0 ? [] : await TrialsAsync(db, turns, ledger, token);
            result.Add(Summarize(market, scans, rows, ledger, trials));
        }
        return result;
    }

    internal static bool IsRegularTrade(DailyTradingTrade trade) =>
        trade.Source is "PaperTradeResult" or "MarketPaperPosition" &&
        !trade.Strategy.StartsWith("Hero Zero|", StringComparison.Ordinal) &&
        !trade.Strategy.StartsWith("Expansion Pair|", StringComparison.Ordinal);

    private static bool Rated(PressureObservation row) => !row.FeedOnly && row.Opinion.Action != "Unrated" &&
        row.Window?.QualifiedAt(row.EndUtc) == true &&
        row.SeenUtc >= row.EndUtc && row.SeenUtc - row.EndUtc <= FuturesPressureEntryPolicy.Validity;

    internal static DailyPressureReview Summarize(string market, PressureObservation[] scans,
        PressureObservation[] rows, DailyTradingTrade[] ledger, IReadOnlyList<PressureTimingTrial> trials)
    {
        var final = rows.Where(r => !r.FeedOnly && r.EntryId != null).ToLookup(r => r.EntryId!.Value);
        var timelyEnds = scans.Where(r => r.SeenUtc >= r.EndUtc &&
            r.SeenUtc - r.EndUtc <= FuturesPressureEntryPolicy.Validity).Select(r => r.EndUtc).ToHashSet();
        var feedOnly = rows.Where(r => r.FeedOnly && r.EntryId == null && r.SeenUtc >= r.EndUtc &&
            r.SeenUtc - r.EndUtc <= FuturesPressureEntryPolicy.Validity && !timelyEnds.Contains(r.EndUtc))
            .OrderBy(r => r.SeenUtc).DistinctBy(r => r.EndUtc).ToArray();
        var closed = ledger.Where(t => t.ClosedAtUtc != null).OrderBy(t => t.ClosedAtUtc).ToArray();
        var entries = new List<PressureTradeReview>();
        foreach (var trade in closed)
        {
            var match = final[trade.SignalId ?? trade.TradeId].Distinct().ToArray();
            if (match.Length != 1 || !Rated(match[0]) || match[0].Selected == null ||
                match[0].Selected != match[0].Opinion.Side ||
                !trade.Symbol.EndsWith(match[0].Selected == Direction.Buy ? "CE" : "PE", StringComparison.OrdinalIgnoreCase))
                continue;
            var opinion = match[0].Opinion;
            entries.Add(new(trade.TradeId, trade.Symbol, trade.OpenedAtUtc, opinion.Action, opinion.Reason, trade.NetRealisedPnl));
        }
        var skipped = entries.Where(e => e.Action == "Wait").ToArray();
        var bookChecks = scans.Where(s => s.BookChecked && s.SeenUtc >= s.EndUtc &&
            s.SeenUtc - s.EndUtc <= FuturesPressureEntryPolicy.Validity).ToArray();
        var keep = closed.Where(t => !skipped.Any(e => e.TradeId == t.TradeId)).ToArray();
        return new(market, scans.Length, scans.Count(Rated), scans.Count(s => s.Window?.Provider == "Groww"),
            closed.Length, entries.Count, closed.Sum(t => t.NetRealisedPnl),
            entries.Count == 0 ? null : keep.Sum(t => t.NetRealisedPnl), Drawdown(closed),
            entries.Count == 0 ? null : Drawdown(keep), -skipped.Sum(e => Math.Min(e.Net, 0m)),
            skipped.Sum(e => Math.Max(e.Net, 0m)), entries, trials)
        {
            DeferredBreaks = scans.Count(s => s.Opinion.Action == "Deferred"),
            FeedOnlyChecks = feedOnly.Length,
            FeedOnlyReady = feedOnly.Count(r => r.Window is { Flips: >= 0 and < 3 } w &&
                w.Market == market && w.QualifiedAt(r.EndUtc)),
            BookChecks = bookChecks.Length,
            BookScans = bookChecks.Count(s => s.Book is { Minutes: 5, MinimumCoverage: >= 40,
                ChangedSeconds: >= 120 } b && b.AsOfUtc < s.EndUtc && s.EndUtc - b.AsOfUtc <= TimeSpan.FromSeconds(8)),
            FeedChecks = scans.Count(s => s.UpstoxReady.HasValue && s.GrowwReady.HasValue),
            LateScans = scans.Length == 0 ? null : scans.Count(s => s.SeenUtc - s.EndUtc > FuturesPressureEntryPolicy.Validity),
            FeedDetails = scans.SelectMany(s => new[] {
                    (Provider:"Upstox", Minute:s.UpstoxMinute, s.EndUtc),
                    (Provider:"Groww", Minute:s.GrowwMinute, s.EndUtc),
                    (Provider:"Groww quotes", Minute:s.GrowwQuoteMinute, s.EndUtc) })
                .Where(x => x.Provider != "Groww quotes" || x.Minute != null)
                .GroupBy(x => (x.Provider, State:x.Minute?.Detail ?? x.Minute?.State ?? "Unverified"))
                .Select(g =>
                {
                    var summary = new PressureFeedSummary(g.Key.Provider, g.Key.State, g.Count());
                    var last = g.MaxBy(x => x.EndUtc);
                    if (last.Minute is not { } m || m.State == "Ready" ||
                        m is { Samples: 0, IncompleteSize: 0, MissingBook: 0, InsideSpread: 0, FirstGap: null }
                        && m.Detail == null) return summary;
                    var detail = FormattableString.Invariant($"{m.Samples} classified trades · {m.ClassifiedPercent}% volume · {m.IncompleteSize} partial sizes · {m.MissingBook} missing books · {m.InsideSpread} inside spread · {m.VerifiedPauses} verified pauses");
                    if (m.FirstGap != null) detail += $" · first gap: {m.FirstGap}";
                    if (m.CounterProof != null) detail += $" · counter: {m.CounterProof}";
                    if (m.IdentifiedSizePercent is int limit) detail += $" · identifiable size before classification: {limit}%";
                    if (m.RecoveredBooks > 0) detail += $" · delayed matches: {m.RecoveredBooks}";
                    return summary with { LastBlockedMinuteEndUtc = last.EndUtc, LastDetail = detail };
                })
                .Concat(scans.Where(s => s.SensexOptions != null)
                    .GroupBy(s => s.SensexOptions!.Cause ?? s.SensexOptions.State)
                    .Select(g =>
                    {
                        var last = g.MaxBy(s => s.EndUtc)!.SensexOptions!;
                        var detail = last.Leg;
                        if (last.Samples != null)
                            detail = FormattableString.Invariant($"{detail} · {last.Samples} classified trades · {last.ClassifiedPercent}% volume");
                        else if (last.Votes != null)
                            detail = FormattableString.Invariant($"{last.Votes}/10 stocks · {last.Core}/3 core");
                        if (last.IdentifiedSizePercent is int limit) detail += $" · identifiable size before classification: {limit}%";
                        return new PressureFeedSummary("Options + stocks", g.Key, g.Count())
                            { LastBlockedMinuteEndUtc = last.BlockedMinuteEndUtc, LastDetail = detail };
                    }))
                .Concat(LateHistory(scans))
                .OrderByDescending(g => g.Provider,StringComparer.Ordinal).ThenByDescending(g => g.Count)
                .ThenBy(g => g.State, StringComparer.Ordinal).ToArray(),
            UpstoxReady = scans.Count(s => s.UpstoxReady == true),
            OptionRescues = scans.Count(s => market == "sensex" && s.SensexOptions?.State == "Ready" &&
                s.UpstoxReady == false && s.GrowwReady == false && s.Window?.QualifiedAt(s.EndUtc) == true),
            GrowwReady = scans.Count(s => s.GrowwReady == true),
            GrowwRescues = scans.Count(s => s.GrowwReady == true && s.UpstoxReady == false)
        };
    }

    private static IEnumerable<PressureFeedSummary> LateHistory(PressureObservation[] scans)
    {
        static string Ms(int? value) => value.HasValue
            ? value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—";
        var late = scans.Where(s => s.SeenUtc - s.EndUtc > FuturesPressureEntryPolicy.Validity).ToArray();
        var unknown = late.Count(s => s.MinuteArrival?.EndUtc != s.EndUtc || s.MinuteArrival.First is null);
        if (unknown > 0) yield return new("Late scan · unknown", "TimingUnavailable", unknown);
        foreach (var group in late.Where(s => s.MinuteArrival?.EndUtc == s.EndUtc && s.MinuteArrival.First != null)
                 .GroupBy(s => (s.MinuteArrival!.Provider, s.MinuteArrival.Stage)))
        {
            var row = group.MaxBy(s => s.EndUtc)!;
            var trace = row.MinuteArrival!;
            var attempt = trace.Retry ?? trace.First;
            var time = row.EndUtc.ToOffset(TimeSpan.FromMinutes(330));
            var description = FormattableString.Invariant($"{time:HH:mm} IST · ms after close · first request {Ms(trace.First.RequestedMs)}");
            if (trace.OtherProvider != null && trace.OtherStartedMs.HasValue)
                description += $" · {trace.OtherProvider} began {Ms(trace.OtherStartedMs)}, {trace.OtherOutcome}";
            if (trace.Retry != null)
            {
                description += $" · retry {Ms(attempt.RequestedMs)}";
                description += $" · first outcome {(trace with { Retry = null }).Stage}";
                if (trace.First.FailureMs != null) description += $" at {Ms(trace.First.FailureMs)}";
            }
            if (attempt.FailureMs != null) description += $" · {attempt.Failure} at {Ms(attempt.FailureMs)}";
            description += $" · futures returned/saved {Ms(attempt.FutureReturnedMs)}/{Ms(attempt.FutureSavedMs)}";
            if (attempt.RequestedSpot)
                description += $" · index returned/saved {Ms(attempt.SpotReturnedMs)}/{Ms(attempt.SpotSavedMs)}";
            description += FormattableString.Invariant($" · scan {(int)(row.SeenUtc-row.EndUtc).TotalMilliseconds}");
            yield return new($"Late scan · {group.Key.Provider}", group.Key.Stage, group.Count()) { LastDetail = description };
        }
    }

    private static decimal Drawdown(IEnumerable<DailyTradingTrade> trades)
    {
        decimal balance = 0, peak = 0, worst = 0;
        foreach (var t in trades)
        {
            balance += t.NetRealisedPnl;
            peak = Math.Max(balance, peak);
            worst = Math.Max(worst, peak - balance);
        }
        return worst;
    }

    // The snapshot time is the poll minute, not an exchange execution timestamp.
    // Start in the NEXT full minute. Never choose strikes, provider or expiry
    // based on which of the later marks happen to be available.
    private static async Task<PressureTimingTrial[]> TrialsAsync(TradingDbContext db,
        PressureObservation[] turns, DailyTradingTrade[] ledger, CancellationToken token)
    {
        var ids = turns.Select(t => t.Underlying).Distinct().ToArray();
        var minutes = turns.SelectMany(t => new[] { t.EndUtc.AddMinutes(1), t.EndUtc.AddMinutes(2),
            t.EndUtc.AddMinutes(6) }).Distinct().ToArray();
        var snapshots = await db.OptionChainSnapshots.AsNoTracking().Where(s =>
            ids.Contains(s.UnderlyingInstrumentId) && minutes.Contains(s.SourceTimestampUtc) &&
            s.IsFresh && s.IsValid && (s.Source == "GrowwOptionChainApiV1" || s.Source == "UpstoxOptionChainApiV2"))
            .OrderBy(s => s.ReceivedAtUtc).ThenBy(s => s.ExpiryDate).ThenBy(s => s.Source).ToListAsync(token);
        var byTime = snapshots.ToLookup(s => (s.UnderlyingInstrumentId, s.SourceTimestampUtc));
        var exchange = turns[0].Market == "sensex" ? "BSE" : "NSE";
        var picks = turns.Select(t =>
        {
            var first = byTime[(t.Underlying, t.EndUtc.AddMinutes(1))].FirstOrDefault();
            var call = t.Opinion.Side == Direction.Buy;
            return (Row: t, First: first, Mark: Pick(first, call, t.Spot, null));
        }).ToArray();
        var symbols = picks.Where(p => p.Mark != null).Select(p => p.Mark!.TradingSymbol).Distinct().ToArray();
        var lots = await db.Instruments.AsNoTracking().Where(i => i.Exchange == exchange &&
            symbols.Contains(i.TradingSymbol) && i.LotSize > 1 && i.ExpiryDate != null)
            .Select(i => new { i.TradingSymbol, i.ExpiryDate, i.LotSize }).ToListAsync(token);
        var trials = new List<PressureTimingTrial>();
        var reservedUntil = DateTimeOffset.MinValue;
        foreach (var (row, first, mark) in picks)
        {
            var call = row.Opinion.Side == Direction.Buy;
            var trial = new PressureTimingTrial(row.SeenUtc, call ? "CE" : "PE", "Missing marks");
            var at = row.EndUtc.AddMinutes(1);
            var held = ledger.FirstOrDefault(t => t.OpenedAtUtc < at &&
                (!t.ClosedAtUtc.HasValue || t.ClosedAtUtc > row.SeenUtc));
            if (held != null || at < reservedUntil)
            {
                trials.Add(trial with { Status = held != null ? "Already in trade" : "Overlapping turn" });
                continue;
            }
            reservedUntil = at.AddMinutes(6);
            if (first == null || mark == null || first.ExpiryDate < DateOnly.FromDateTime(at.UtcDateTime))
            {
                trials.Add(trial);
                continue;
            }
            var units = lots.Where(l => l.TradingSymbol == mark.TradingSymbol && l.ExpiryDate == first.ExpiryDate)
                .Select(l => l.LotSize).Distinct().ToArray();
            trial = trial with { Symbol = mark.TradingSymbol, Source = first.Source };
            if (units.Length != 1)
            {
                trials.Add(trial with { Status = "Unverified lot" });
                continue;
            }
            OptionChainSnapshot? Next(int offset) => byTime[(row.Underlying, at.AddMinutes(offset))]
                .FirstOrDefault(s => s.Source == first.Source && s.ExpiryDate == first.ExpiryDate);
            var later = Next(1);
            var finish = Next(5);
            trials.Add(Price(trial, first, later, finish, units[0], exchange, ledger));
        }
        return trials.ToArray();
    }

    internal static PressureTimingTrial Price(PressureTimingTrial trial, OptionChainSnapshot first,
        OptionChainSnapshot? later, OptionChainSnapshot? finish, int units, string exchange, DailyTradingTrade[] ledger)
    {
        var at = first.SourceTimestampUtc;
        if (later == null || finish == null || trial.Symbol == null || units <= 1 ||
            at <= trial.AtUtc || at - trial.AtUtc > TimeSpan.FromMinutes(1) ||
            later.SourceTimestampUtc != at.AddMinutes(1) || finish.SourceTimestampUtc != at.AddMinutes(5) ||
            later.Source != first.Source || finish.Source != first.Source ||
            later.ExpiryDate != first.ExpiryDate || finish.ExpiryDate != first.ExpiryDate ||
            later.UnderlyingInstrumentId != first.UnderlyingInstrumentId ||
            finish.UnderlyingInstrumentId != first.UnderlyingInstrumentId) return trial;
        GrowwOptionContract? Same(OptionChainSnapshot s) => Pick(s, trial.Side == "CE", 0, trial.Symbol);
        var mark = Same(first);
        var wait = Same(later);
        var exit = Same(finish);
        if (mark == null || exit == null || wait == null || wait.Volume <= mark.Volume ||
            exit.Volume <= wait.Volume) return trial;
        var overlap = ledger.FirstOrDefault(t => t.OpenedAtUtc >= at && t.OpenedAtUtc <= finish.ReceivedAtUtc);
        decimal Net(decimal entry) => (exit.LastPrice - entry) * units -
            PaperTradingCostModel.CalculateOptionCharges([new(PaperOptionTransactionSide.Buy, entry, units),
                new(PaperOptionTransactionSide.Sell, exit.LastPrice, units)], exchange).Total;
        return trial with { Status = "Estimated", Units = units,
            EarlierAtUtc = first.ReceivedAtUtc, LaterAtUtc = later.ReceivedAtUtc, EndAtUtc = finish.ReceivedAtUtc,
            EarlierNet = Net(mark.LastPrice), LaterNet = Net(wait.LastPrice),
            OverlapSymbol = overlap?.Symbol, OverlapNet = overlap?.ClosedAtUtc == null ? null : overlap.NetRealisedPnl };
    }

    private static GrowwOptionContract? Pick(OptionChainSnapshot? snapshot, bool call, decimal spot, string? symbol)
    {
        if (snapshot == null || snapshot.ReceivedAtUtc < snapshot.SourceTimestampUtc ||
            snapshot.ReceivedAtUtc >= snapshot.SourceTimestampUtc.AddMinutes(1)) return null;
        try
        {
            var strikes = JsonSerializer.Deserialize<Payload>(snapshot.PayloadJson, Web)?.SelectedStrikes;
            if (strikes == null) return null;
            var option = strikes.Where(s => s is { StrikePrice: > 0 })
                .OrderBy(s => Math.Abs(s.StrikePrice - spot)).ThenBy(s => s.StrikePrice)
                .Select(s => call ? s.Call : s.Put).FirstOrDefault(c => symbol == null || c?.TradingSymbol == symbol);
            return option is { LastPrice: > 0, Volume: > 0, TradingSymbol: not null } &&
                option.TradingSymbol.EndsWith(call ? "CE" : "PE", StringComparison.OrdinalIgnoreCase) ? option : null;
        }
        catch (JsonException) { return null; }
    }
}
