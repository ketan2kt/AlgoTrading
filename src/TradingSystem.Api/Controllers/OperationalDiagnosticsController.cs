using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using TradingSystem.Application.Diagnostics;
using TradingSystem.Application.Execution;

namespace TradingSystem.Api.Controllers;

[ApiController]
[AllowAnonymous]
[EnableRateLimiting("diagnostics")]
[Route("api/internal/diagnostics")]
public sealed class OperationalDiagnosticsController(
    IOperationalAutomationReportReader operationalReports,
    IEngineEvidenceReader engineEvidence,
    IOptions<ReadOnlyDiagnosticsOptions> options) : ControllerBase
{
    private const string ApiKeyHeader = "X-Sarthi-Diagnostics-Key";


    [HttpGet("sensex-volume")]
    public async Task<ActionResult<SensexVolumeReport>> GetSensexVolume(
        [FromServices] ISensexVolumeAudit audit, CancellationToken cancellationToken)
    {
        var authorization = AuthorizeRequest();
        if (authorization is not null) return authorization;
        var report = await audit.ReadAsync(cancellationToken);
        return report is null ? NoContent() : Ok(report);
    }

    [HttpGet("engine-evidence")]
    public async Task<ActionResult<EngineEvidencePage>> GetEngineEvidence(
        [FromQuery] DateOnly date, [FromQuery] string market = "all",
        [FromQuery] int offset = 0, [FromQuery] int limit = 200,
        CancellationToken cancellationToken = default)
    {
        var authorization = AuthorizeRequest();
        if (authorization is not null) return authorization;
        if (date == default || offset < 0 || offset > 100_000 || limit is < 1 or > 500)
            return BadRequest("A date, nonnegative bounded offset and limit from 1 to 500 are required.");
        try { return Ok(await engineEvidence.ReadAsync(date, market, offset, limit, cancellationToken)); }
        catch (ArgumentOutOfRangeException exception)
        {
            ModelState.AddModelError(nameof(market), exception.Message);
            return ValidationProblem(ModelState);
        }
    }

    [HttpGet("operational")]
    public async Task<ActionResult<IReadOnlyList<OperationalAutomationReport>>> GetOperational(
        [FromQuery] DateOnly? date,
        [FromQuery] string market = "all",
        CancellationToken cancellationToken = default)
    {
        var authorization = AuthorizeRequest();
        if (authorization is not null) return authorization;
        try
        {
            return Ok(await operationalReports.GetLatestAsync(date, market, cancellationToken));
        }
        catch (ArgumentOutOfRangeException exception)
        {
            ModelState.AddModelError(nameof(market), exception.Message);
            return ValidationProblem(ModelState);
        }
    }


    private ActionResult? AuthorizeRequest()
    {
        Response.Headers.CacheControl = "no-store";
        var configuredKey = options.Value.ReadOnlyApiKey;
        if (!ReadOnlyDiagnosticsKeyValidator.IsConfigured(configuredKey)) return NotFound();
        var suppliedKey = Request.Headers[ApiKeyHeader].FirstOrDefault();
        return ReadOnlyDiagnosticsKeyValidator.IsAuthorized(configuredKey, suppliedKey)
            ? null
            : Unauthorized();
    }
}
