using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Broker;
using TradingSystem.Application.Execution;
using TradingSystem.Domain;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

internal sealed partial class AutomatedPaperTradingService
{
    internal async Task<bool> ProtectCommittedStopsAsync(CancellationToken token)
    {
        if (protectionQuotes is null) return false;
        var now = timeProvider.GetUtcNow();
        var local = now.ToOffset(TimeSpan.FromHours(5.5));
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            TimeOnly.FromDateTime(local.DateTime) < new TimeOnly(9, 15) ||
            TimeOnly.FromDateTime(local.DateTime) > new TimeOnly(15, 30)) return false;
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        db.Database.SetCommandTimeout(2);
        var instrument = await db.Instruments.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Type == InstrumentType.Index && x.Exchange == "NSE" && x.TradingSymbol == "NIFTY" && x.IsActive, token);
        if (instrument is null) return false;
        var start = new DateTimeOffset(local.Date, local.Offset).ToUniversalTime().AddHours(9).AddMinutes(15);
        var end = start.AddMinutes(375);
        var signals = await LoadSessionSignalsAsync(db, instrument.Id, start.AddDays(-options.Value.PositionRecoveryLookbackDays), end, token);
        var trades = await RebuildTradeStateAsync(db, signals, start, end, token);
        foreach (var open in trades.OpenPositions)
        {
            var option = await db.Instruments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == open.Entry.InstrumentId, token);
            if (option?.Type is not (InstrumentType.CallOption or InstrumentType.PutOption) ||
                !protectionQuotes.TryGet(new(option.Exchange, "FNO", option.TradingSymbol), timeProvider.GetUtcNow(), out var quote, open.Entry.UpdatedAtUtc)) continue;
            var outcome = $"LiveProtectionDesired:{open.Signal.SignalId:N}";
            var receipt = await db.MarketStrategyAudits.AsNoTracking().Where(x => x.Market == "nifty" && x.Outcome == outcome)
                .OrderByDescending(x => x.CandleTimeUtc).Select(x => x.ReasonsJson).FirstOrDefaultAsync(token);
            var stop = AutomaticLiveExecutionService.TryReadDesiredStop(receipt, out var saved)
                ? open.Entry.Direction == Direction.Buy ? Math.Max(open.StopLoss, saved) : Math.Min(open.StopLoss, saved)
                : open.StopLoss;
            var price = quote.BidPrice!.Value; // Preserve Nifty's existing bid exit.
            if (!(open.Entry.Direction == Direction.Buy ? price <= stop : price >= stop)) continue;
            var manual = await ManualTradeExitRequest.ExistsAsync(db, "nifty", open.Signal.SignalId, token);
            var killJson = await db.ApplicationSettings.AsNoTracking().Where(x => x.Mode == TradingMode.Paper && x.Key == "EmergencyKillSwitch")
                .Select(x => x.ValueJson).SingleOrDefaultAsync(token);
            var kill = bool.TryParse(killJson, out var active) && active;
            var reason = NiftyOpenPositionDecisionPolicy.ResolveExit(open.Entry.Direction, price, stop, open.Target,
                TimeOnly.FromDateTime(local.DateTime), ParseTime(options.Value.ForcedExit), true, true, manual, kill,
                false, false, false);
            using var cycle = evidenceRecorder.BeginReplayCycle("nifty", "regular", "management", timeProvider.GetUtcNow(), deferExecutionClocks: true);
            await CompleteCloseAsync(scope.ServiceProvider, trades, open, option, price, reason, false, false,
                new(false, 0m, []), token, quote);
        }
        return trades.OpenPositions.Count > 0;
    }
}
