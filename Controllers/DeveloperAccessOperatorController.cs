using AZOA.WebAPI.Models.DeveloperAccess;
using AZOA.WebAPI.Services.DeveloperAccess;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// Operator queue for developer-access requests; see <c>Services/DeveloperAccess/AGENTS.md</c>.
/// Operator sessions only (never API keys or members); a decision needs a recent login.
/// </summary>
[ApiController]
[Route("api/operator/developer-access")]
[Authorize(Policy = "NodeOperatorSession")]
public sealed class DeveloperAccessOperatorController(DeveloperAccessService service) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] int limit = 50, CancellationToken ct = default)
    {
        Response.Headers.CacheControl = "no-store";
        var result = await service.ListAsync(status, limit, ct);
        return result.IsError ? StatusCode(DeveloperAccessHttp.Status(result.Code), result) : Ok(result);
    }

    [HttpPost("{userId:guid}/decision")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Decide(Guid userId, [FromBody] DeveloperAccessDecisionBody body, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!HttpContext.TryGetOperatorActor(out var actor)) return Unauthorized();
        var result = await service.DecideAsync(userId, body ?? new DeveloperAccessDecisionBody(), actor, ct);
        return result.IsError ? StatusCode(DeveloperAccessHttp.Status(result.Code), result) : Ok(result);
    }
}
