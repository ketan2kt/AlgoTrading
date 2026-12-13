using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TradingSystem.Application.Execution;
using TradingSystem.Application.Research.Swing;

namespace TradingSystem.Api.Controllers;

[ApiController, Authorize(Roles = "Administrator"), EnableRateLimiting("swing-ledger")]
[Route("api/research/swing-automation")]
public sealed class SwingAutomationController(ISwingAutomationReader reader) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SwingAutomationView>>> All(CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await reader.ReadAllAsync(token));
    }

    [HttpGet("{market}")]
    public async Task<ActionResult<SwingAutomationView>> Read(string market, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (!SwingOpportunityScanner.Markets.Contains(market)) return BadRequest("Unsupported market.");
        return Ok(await reader.ReadAsync(market, token));
    }
}
