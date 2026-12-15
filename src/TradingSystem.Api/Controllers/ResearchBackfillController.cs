using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TradingSystem.Application.Broker;
using TradingSystem.Domain.Trading;
using TradingSystem.Infrastructure.MarketData;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Api.Controllers;

[Authorize(Roles = "Administrator")]
[ApiController]
[Route("api/market-analysis/backfill")]
public sealed class ResearchBackfillController(IGrowwReadOnlyGateway groww,
    TradingDbContext db, TimeProvider clock) : ControllerBase
{
    [ValidateAntiForgeryToken]
    [HttpPost]
    public async Task<ActionResult<ResearchBackfillResponse>> Backfill(
        ResearchBackfillRequest request, CancellationToken cancellationToken)
    {
        var symbol = request.Market.Trim().ToLowerInvariant() switch
        {
            "nifty" => "NIFTY",
            "sensex" => "SENSEX",
            _ => null
        };
        if (symbol is null) return BadRequest("Market must be nifty or sensex.");
        if (request.From > request.To || request.To.DayNumber - request.From.DayNumber >= 31)
            return BadRequest("Backfill range must be between one and 31 calendar days.");
        var instrument = await db.Instruments.SingleOrDefaultAsync(value =>
            value.TradingSymbol == symbol && value.Type == InstrumentType.Index && value.IsActive,
            cancellationToken);
        if (instrument?.GrowwSymbol is null)
            return Conflict("Synchronise the official Groww instrument master first.");
        var india = FindIndiaTimeZone();
        DateTimeOffset Utc(DateOnly date, TimeOnly time)
        {
            var local = date.ToDateTime(time);
            return new DateTimeOffset(local, india.GetUtcOffset(local)).ToUniversalTime();
        }
        var start = Utc(request.From, new TimeOnly(9, 15));
        var end = Utc(request.To.AddDays(1), new TimeOnly(0, 0));
        var payload = await groww.GetHistoricalCandlesAsync(new(instrument.Exchange, "CASH",
            instrument.GrowwSymbol, start, end, "1minute"), cancellationToken);
        if (payload.Source != "Groww" || payload.IntervalInMinutes != 1)
            return Conflict("Unexpected index history source or interval.");
        var added = await new GrowwHistoricalCandleImporter(db).ImportAsync(
            instrument, payload, clock.GetUtcNow(), cancellationToken, start, end);
        return Ok(new ResearchBackfillResponse(symbol, request.From, request.To,
            payload.Candles.Count, added, payload.Candles.Count - added));
    }

    private static TimeZoneInfo FindIndiaTimeZone()
    {
        foreach (var id in new[] { "India Standard Time", "Asia/Kolkata" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
        throw new InvalidOperationException("India time zone is unavailable.");
    }
}

public sealed record ResearchBackfillRequest(string Market, DateOnly From, DateOnly To);
public sealed record ResearchBackfillResponse(string Market, DateOnly From, DateOnly To,
    int Received, int Added, int Existing);
