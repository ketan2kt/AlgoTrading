using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class MultiMarketPaperTradingService
{
    internal async Task<bool> ProtectCommittedStopsAsync(string market, CancellationToken token)
    {
        var local = timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            TimeOnly.FromDateTime(local.DateTime) < new TimeOnly(9, 15) ||
            TimeOnly.FromDateTime(local.DateTime) > new TimeOnly(15, 30)) return false;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        db.Database.SetCommandTimeout(2);
        var quotes = scope.ServiceProvider.GetRequiredService<ProtectionQuoteCache>();
        var active = await db.MarketPaperPositions.Where(x => x.Market == market && x.Status == "Active" &&
            !x.Strategy.StartsWith("Hero Zero|") && !x.Strategy.StartsWith(IntradayExpansionPairService.StrategyPrefix))
            .ToArrayAsync(token);
        foreach (var position in active)
        {
            var instrument = await db.Instruments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == position.ExecutionInstrumentId, token);
            if (instrument is null || !quotes.TryGet(new(instrument.Exchange, "FNO", instrument.TradingSymbol), timeProvider.GetUtcNow(), out var quote, position.OpenedAtUtc)) continue;
            var now = timeProvider.GetUtcNow();
            var price = quote.LastPrice; // Existing Sensex/Bank paper exit convention.
            var stopHit = position.Direction == Direction.Buy ? price <= position.StopLoss : price >= position.StopLoss;
            var positiveFloorHit = false;
            if (!stopHit && position.BankNiftyTrailFloorNet is > 0m &&
                BankNiftyConfirmedTrail.Applies(market, position.Strategy) && position.InitialStopLoss is > 0m)
            {
                var source = GrowwQuoteTimestamp.ToUtc(quote.LastTradeTimeEpochMilliseconds)!.Value;
                var direction = instrument.Type == InstrumentType.PutOption ? Direction.Sell : Direction.Buy;
                positiveFloorHit = BankNiftyConfirmedTrail.Evaluate(new(Floor: position.BankNiftyTrailFloorNet),
                    position.OpenedAtUtc, now, direction, position.EntryPrice,
                    Math.Abs(position.EntryPrice - position.InitialStopLoss.Value), instrument.LotSize,
                    position.RemainingQuantity, position.RealisedPnl,
                    new(quote.BidPrice!.Value, quote.OfferPrice!.Value, quote.BidQuantity!.Value, now, source)).Exit;
            }
            if (!stopHit && !positiveFloorHit) continue;
            var manual = await ManualTradeExitRequest.ExistsAsync(db, market, position.Id, token);
            var reason = manual ? "ManualExit" : stopHit ? "StopLossHit" : BankNiftyConfirmedTrail.ExitReason;
            if (positiveFloorHit && !stopHit && !manual) price = quote.BidPrice!.Value;
            var units = position.RemainingQuantity;
            var stop = position.StopLoss;
            var costs = PaperTradingCostModel.CalculateOptionCharges([
                new(PaperOptionTransactionSide.Buy, position.EntryPrice, units),
                new(PaperOptionTransactionSide.Sell, price, units)], instrument.Exchange).Total;
            position.Close(price, costs, reason, now);
            db.MarketStrategyAudits.Add(new(Guid.NewGuid(), market, position.UnderlyingInstrumentId, now,
                $"PositionClosed:{position.Id:N}", 0m, JsonSerializer.Serialize(new { positionId = position.Id,
                    exitPrice = price, exitReason = reason, grossPnl = position.RealisedPnl + position.CostsPaid,
                    netPnl = position.RealisedPnl, costs, closedAtUtc = now, fastProtection = true })));
            // Position+receipt commit atomically. A concurrent slow analysis save
            // loses its optimistic token and reloads; it cannot resurrect/oversell.
            db.SystemEvents.Add(new(Guid.NewGuid(), "Information", "FastProtection." + market,
                "Existing committed protection crossed on a fresh cached quote", now,
                JsonSerializer.Serialize(new { position.Id, instrument.TradingSymbol, quote, stop, units, reason, observedAtUtc = now })));
            await db.SaveChangesAsync(token);
            liveWakeSignal.Notify();
            favourablePriceByPosition.TryRemove(position.Id, out _);
            bankTrailSamples.TryRemove(position.Id, out _);
            // Audit I/O follows the durable close, never delays its trigger.
            using var cycle = evidenceRecorder.BeginReplayCycle(market, "positions", "management", now);
            await evidenceRecorder.RecordReplaySnapshotAsync(market, "positions", "management-option-quote", quote.Source,
                new { instrument.Id, instrument.TradingSymbol, quote, receivedAtUtc = now }, token);
            await evidenceRecorder.RecordCurrentReplayExecutionClockAsync("Exit", now, token);
            await evidenceRecorder.RecordReplayEventAsync(market, "positions", "PositionDecision", reason, now,
                new { position.Id, price, stop, units, fastProtection = true }, token);
            await evidenceRecorder.RecordReplayEventAsync(market, "positions", "PaperPositionCommitted", reason, now,
                new { position.Id, position.RemainingQuantity, position.RealisedPnl }, token);
        }
        return active.Length > 0;
    }
}
