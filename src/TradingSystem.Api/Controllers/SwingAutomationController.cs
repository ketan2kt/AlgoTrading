using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.Api.Controllers;

[ApiController, Authorize(Roles = "Administrator"), EnableRateLimiting("diagnostics")]
[Route("api/research/swing-automation")]
public sealed class SwingAutomationController(ISwingAutomationReader reader) : ControllerBase
{
    [HttpGet("{market}")]
    public async Task<ActionResult<SwingAutomationView>> Read(string market, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (!SwingOpportunityScanner.Markets.Contains(market)) return BadRequest("Unsupported market.");
        return Ok(await reader.ReadAsync(market, token));
    }
}
