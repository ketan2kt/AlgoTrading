using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.Api.Controllers;

[ApiController]
[Authorize(Roles = "Administrator")]
[EnableRateLimiting("diagnostics")]
[Route("api/research/swing-scanner")]
public sealed class SwingScannerBoardController(SwingScannerBoardService board) : ControllerBase
{
    [HttpGet("{market}")]
    public async Task<ActionResult<SwingScannerBoard>> Read(string market, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (!SwingOpportunityScanner.Markets.Contains(market)) return BadRequest("Unsupported market.");
        try { return Ok(await board.ReadAsync(market, token)); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return StatusCode(504, new { message = "Swing data request timed out. No order was created; retry the scan." }); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or System.Text.Json.JsonException or
            ArgumentException or FormatException or TradingSystem.Application.Broker.GrowwApiException)
        { return StatusCode(503, new { message = "Swing data is unavailable or invalid. Check the read-only data connection and retry; no order was created." }); }
    }
}
