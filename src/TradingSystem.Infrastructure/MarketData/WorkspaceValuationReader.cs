using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.MarketData;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.Execution;
using TradingSystem.Infrastructure.Diagnostics;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.MarketData;

// Read-only, bounded lifecycle queries. No chart/history/calendar, broker HTTP,
// policy evaluation, recording writes or mutation of authoritative trading marks.
internal sealed class WorkspaceValuationReader(TradingDbContext db, ProtectionQuoteCache quotes,
    TimeProvider clock, IOptions<AutomatedPaperTradingOptions> options, WorkspaceOptionStreamCache? stream = null,
    UpstoxPaperDataClient? upstox = null, WorkspacePremiumDisplay? premiums = null,
    SensexContinuationFeed? continuation = null) : IWorkspaceValuationReader
{
    public async Task<WorkspaceValuationSnapshot> GetAsync(string market, CancellationToken token)
    {
        if (market is not ("nifty" or "sensex")) throw new ArgumentOutOfRangeException(nameof(market));
        var readAt = clock.GetUtcNow();
        var local = readAt.ToOffset(TimeSpan.FromHours(5.5));
        var start = new DateTimeOffset(local.Date, local.Offset).ToUniversalTime();
        var end = start.AddDays(1);
        db.Database.SetCommandTimeout(2);
        var positions = await db.MarketPaperPositions.AsNoTracking().Where(p => p.Market == market &&
            (p.Status == "Active" || p.OpenedAtUtc >= start && p.OpenedAtUtc < end)).ToArrayAsync(token);
        var instrumentIds = positions.Select(p => p.ExecutionInstrumentId).ToHashSet();
        var legs = new Dictionary<string, BrokerOrderSnapshot>(StringComparer.Ordinal);
        var filledPayloads = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = new Dictionary<Guid, PaperTradeResult>();
        var signals = Array.Empty<Guid>();
        if (market == "nifty")
        {
            var since = start.AddDays(-options.Value.PositionRecoveryLookbackDays);
            signals = await (from s in db.Signals.AsNoTracking() join i in db.Instruments.AsNoTracking()
                on s.InstrumentId equals i.Id where i.TradingSymbol == "NIFTY" && i.Exchange == "NSE" &&
                i.Type == InstrumentType.Index && s.MarketDataTimestampUtc >= since && s.MarketDataTimestampUtc < end
                && !db.PaperTradeResults.Any(r => r.SignalId == s.Id && r.ClosedAtUtc < start)
                select s.Id).ToArrayAsync(token);
            var references = signals.SelectMany(id => new[] { $"{id:N}-ENTRY", $"{id:N}-ADDON", $"{id:N}-PARTIAL", $"{id:N}-EXIT" }).ToArray();
            var events = await db.PaperBrokerEvents.AsNoTracking().Where(e => references.Contains(e.ClientReference) &&
                (e.EventType == "OrderFilled" || e.EventType == "OrderSubmitted")).OrderByDescending(e => e.Sequence)
                .Select(e => new { e.ClientReference, e.EventType, e.PayloadJson, e.OccurredAtUtc }).ToArrayAsync(token);
            foreach (var group in events.GroupBy(e => e.ClientReference))
            {
                var row = group.FirstOrDefault(e => e.EventType == "OrderFilled");
                var submitted = group.FirstOrDefault(e => e.EventType == "OrderSubmitted");
                var fill = LiveFillPnl.ReadPaperLeg(row?.PayloadJson);
                if (row is null || submitted is null || fill is null) continue;
                using var data = JsonDocument.Parse(submitted.PayloadJson);
                var root = data.RootElement;
                using var fillData = JsonDocument.Parse(row.PayloadJson);
                var leg = new BrokerOrderSnapshot(row.ClientReference, root.GetProperty("brokerOrderId").GetString()!,
                    root.GetProperty("instrumentId").GetGuid(), (Direction)root.GetProperty("direction").GetInt32(),
                    root.GetProperty("requestedQuantity").GetInt32(), fill.Qty, fill.Price,
                    (OrderState)fillData.RootElement.GetProperty("state").GetInt32(), row.OccurredAtUtc);
                legs.Add(row.ClientReference, leg);
                filledPayloads.Add(row.ClientReference, row.PayloadJson);
            }
            results = await db.PaperTradeResults.AsNoTracking().Where(r => signals.Contains(r.SignalId))
                .ToDictionaryAsync(r => r.SignalId, token);
            foreach (var leg in legs.Values) instrumentIds.Add(leg.InstrumentId);
        }
        var instruments = await db.Instruments.AsNoTracking().Where(i => instrumentIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, token);
        var now = clock.GetUtcNow();
        var rows = new List<WorkspacePositionValuation>();
        var active = new List<(string Key, GrowwQuoteRequest Request)>();
        foreach (var position in positions)
        {
            if (!instruments.TryGetValue(position.ExecutionInstrumentId, out var instrument)) continue;
            if (position.Status == "Active") Track(instrument);
            var mark = ReadQuote(instrument, position.OpenedAtUtc, now);
            var pnl = mark.Price.HasValue ? WorkspaceOpenPnl.FromPosition(position, instrument.Exchange, mark.Price) : null;
            rows.Add(new(position.Id, position.UpdatedAtUtc, position.ClosedAtUtc,
                position.Status == "Active" ? mark.Price : null, pnl, mark.Quote, position.Quantity, position.EntryPrice)
            { RemainingUnits = position.Quantity - position.PartialExitQuantity, PremiumStop = position.StopLoss });
        }
        foreach (var id in signals)
        {
            if (!legs.TryGetValue($"{id:N}-ENTRY", out var entry) || !instruments.TryGetValue(entry.InstrumentId, out var instrument)) continue;
            legs.TryGetValue($"{id:N}-EXIT", out var exit);
            results.TryGetValue(id, out var result);
            legs.TryGetValue($"{id:N}-ADDON", out var addOn);
            var units = entry.FilledQuantity + (addOn?.FilledQuantity ?? 0);
            var averageEntry = (entry.AverageFillPrice!.Value * entry.FilledQuantity +
                (addOn?.AverageFillPrice.GetValueOrDefault() ?? 0) * (addOn?.FilledQuantity ?? 0)) / units;
            var remaining = units - (legs.GetValueOrDefault($"{id:N}-PARTIAL")?.FilledQuantity ?? 0);
            var closed = result?.ClosedAtUtc ?? (exit?.FilledQuantity >= remaining ? exit.UpdatedAtUtc : null);
            if (closed is null) Track(instrument);
            var mark = ReadQuote(instrument, entry.UpdatedAtUtc, now);
            // Do not advertise still-live units after an incomplete final fill.
            var pnl = closed is null && exit is null && mark.Price.HasValue ? WorkspaceOpenPnl.FromJournal(id, entry.Direction, mark.Price, filledPayloads) : null;
            var positionAt = legs.Where(x => x.Key.StartsWith(id.ToString("N"), StringComparison.Ordinal))
                .Max(x => x.Value.UpdatedAtUtc);
            rows.Add(new(id, positionAt, closed, closed is null ? mark.Price : null, pnl, mark.Quote, units, averageEntry)
            { RemainingUnits = remaining - (exit?.FilledQuantity ?? 0) });
        }
        var pair = premiums?.ForDisplay(market, now);
        if (pair != null && !pair.Include(active)) pair = null;
        stream?.SetActive(market, active, readAt);
        var observed = clock.GetUtcNow();
        return new(market, readAt, observed, rows)
        {
            PremiumPair = pair?.Sample(stream, observed),
            EntryWatch = market == "sensex" ? continuation?.DisplayWatch(observed) : null
        };

        void Track(Instrument instrument)
        {
            if (upstox?.CachedOptionKey(instrument) is { } key)
                active.Add((key,
                    new(instrument.Exchange, "FNO", instrument.TradingSymbol)));
        }
    }

    private (decimal? Price, WorkspaceQuoteMark Quote) ReadQuote(Instrument instrument, DateTimeOffset entryAt, DateTimeOffset now)
    {
        var request = new GrowwQuoteRequest(instrument.Exchange, "FNO", instrument.TradingSymbol);
        return SelectDisplayQuote(request, entryAt, now, quotes, stream);
    }

    internal static (decimal? Price, WorkspaceQuoteMark Quote) SelectDisplayQuote(GrowwQuoteRequest request,
        DateTimeOffset entryAt, DateTimeOffset now, ProtectionQuoteCache quotes, WorkspaceOptionStreamCache? stream)
    {
        var streamed = stream?.Read(request, now, entryAt);
        var observation = quotes.ForDisplay(request, now, entryAt);
        var fresh = observation is not null && ProtectionQuoteCache.IsFresh(observation, now);
        var bookAt = observation is null ? null : GrowwQuoteTimestamp.ToUtc(observation.Quote.LastTradeTimeEpochMilliseconds);
        if (streamed is not null && (!fresh || streamed.Source >= bookAt))
            return (streamed.Price, new("Fresh", "Upstox stream", streamed.Source, streamed.Received, now));
        var priorStream = stream?.ForDisplay(request, now, entryAt);
        if (!fresh && priorStream is not null && (bookAt is null || priorStream.Source >= bookAt))
            return (null, new("Stale", "Upstox stream", priorStream.Source, priorStream.Received, now));
        return (fresh ? observation!.Quote.LastPrice : null, new(observation is null ? "Unavailable" : fresh ? "Fresh" : "Stale",
            observation?.Quote.Source, observation is null ? null : GrowwQuoteTimestamp.ToUtc(observation.Quote.LastTradeTimeEpochMilliseconds),
            observation?.ReceivedAtUtc, now));
    }
}
