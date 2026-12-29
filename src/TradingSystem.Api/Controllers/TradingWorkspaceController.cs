using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TradingSystem.Application.MarketData;

namespace TradingSystem.Api.Controllers;

[Authorize(Roles = "Administrator")]
[ApiController]
[Route("api/trading-workspace")]
public sealed class TradingWorkspaceController(ITradingWorkspaceReader reader) : ControllerBase
{
    [HttpGet("{market}/strategy-board")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("diagnostics")]
    public async Task<ActionResult> StrategyBoard(string market,
        [FromServices] IStrategyPanelReader panel, CancellationToken token)
    {
        if (market is not ("nifty" or "sensex")) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Ok(await panel.BoardAsync(market, token));
    }

    [HttpGet("{market}/entry-quality")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("diagnostics")]
    public async Task<ActionResult> EntryQuality(string market,
        [FromServices] IStrategyPanelReader panel, CancellationToken token)
    {
        if (market is not ("nifty" or "sensex")) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Ok(await panel.EntriesAsync(market, token));
    }

    [HttpGet("{market}/valuation")]
    public async Task<ActionResult<WorkspaceValuationSnapshot>> GetValuation(string market,
        [FromServices] IWorkspaceValuationSnapshots valuations,
        [FromServices] IWorkspaceIndexQuoteSink quotes, CancellationToken token)
    {
        if (market is not ("nifty" or "sensex")) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Ok((await valuations.GetAsync(market, token)) with { IndexQuote = quotes.Read(market) });
    }
    [HttpGet("nifty")]
    public async Task<ActionResult<TradingWorkspaceSnapshot>> GetNifty(
        [FromQuery] int candleCount = 180,
        CancellationToken cancellationToken = default) =>
        Ok(await reader.GetNiftyAsync(candleCount, cancellationToken));

    [HttpGet("{market}")]
    public async Task<ActionResult<TradingWorkspaceSnapshot>> GetMarket(
        string market, [FromQuery] int candleCount = 180,
        CancellationToken cancellationToken = default)
    {
        if (market is not ("sensex" or "natural-gas")) return NotFound();
        return Ok(await reader.GetAsync(market, candleCount, cancellationToken));
    }
}
