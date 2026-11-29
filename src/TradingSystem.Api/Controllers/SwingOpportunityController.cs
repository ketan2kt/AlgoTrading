using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.Api.Controllers;

public sealed record SwingScanRequest(string Market, DateOnly AsOf, SwingDay[] Days,
    SwingContractSnapshot[] Contracts, SwingPriceBar[]? Hourly = null);

// Explicit, bounded, stateless research surface. No DB mutation, broker calls or order routing.
[ApiController]
[Authorize(Roles = "Administrator")]
[EnableRateLimiting("diagnostics")]
[Route("api/research/swing-opportunities")]
public sealed class SwingOpportunityController(TimeProvider clock) : ControllerBase
{
    [HttpPost("scan")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(2_000_000)]
    public ActionResult<SwingScan> Scan(SwingScanRequest request)
    {
        Response.Headers.CacheControl = "no-store";
        var now = clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5.5));
        if (request.AsOf == default || request.AsOf > DateOnly.FromDateTime(now.DateTime) ||
            request.AsOf == DateOnly.FromDateTime(now.DateTime) && now.TimeOfDay < new TimeSpan(15, 40, 0) ||
            request.Days is null || request.Contracts is null || request.Hourly?.Length > 10000 ||
            request.Days.Any(x => x is null) || request.Contracts.Any(x => x is null || x.Day is null || x.Contract is null) ||
            request.Hourly?.Any(x => x is null) == true)
            return BadRequest("Supply bounded, completed-session research observations.");
        try { return Ok(SwingOpportunityScanner.Scan(request.Market, request.AsOf, request.Days, request.Contracts, request.Hourly)); }
        catch (ArgumentException e) { return BadRequest(e.Message); }
    }
}
