using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.NodeAdmin;
using AZOA.WebAPI.Services.PlatformInvitations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>Operator issuance of platform invitations and invite-attestation revocation; bare JSON bodies (contract), see <c>Services/PlatformInvitations/AGENTS.md</c> §routes.</summary>
[ApiController]
[Route("api/operator")]
[Authorize(Policy = "Operator")]
public sealed class PlatformInvitationOperatorController(PlatformInvitationService invitations) : ControllerBase
{
    [HttpPost("invitations")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Create([FromBody] CreatePlatformInvitationRequest request, CancellationToken ct)
    {
        if (!HttpContext.TryGetOperatorActor(out var actor)) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        var result = await invitations.CreateAsync(request ?? new CreatePlatformInvitationRequest(), actor,
            NodeAdminCaller.From(HttpContext), NodeAdminRequestInfo.From(HttpContext), ct);
        return result.IsError ? Refusal(result) : StatusCode(StatusCodes.Status201Created, result.Result);
    }

    [HttpGet("invitations")]
    public async Task<IActionResult> List([FromQuery] string? status, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var result = await invitations.ListAsync(status, ct);
        return result.IsError ? Refusal(result) : Ok(result.Result);
    }

    [HttpPost("invitations/{id:guid}/revoke")]
    [EnableRateLimiting("financial")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        if (!HttpContext.TryGetOperatorActor(out var actor)) return Unauthorized();
        var result = await invitations.RevokeAsync(id, actor, NodeAdminRequestInfo.From(HttpContext), ct);
        return result.IsError ? Refusal(result) : Ok(result.Result);
    }

    [HttpPost("users/{userId:guid}/invite-attestation/revoke")]
    [EnableRateLimiting("financial")]
    public async Task<IActionResult> RevokeAttestation(Guid userId, CancellationToken ct)
    {
        if (!HttpContext.TryGetOperatorActor(out var actor)) return Unauthorized();
        var result = await invitations.RevokeAttestationAsync(userId, actor, NodeAdminCaller.From(HttpContext), NodeAdminRequestInfo.From(HttpContext), ct);
        return result.IsError ? Refusal(result) : Ok(result.Result);
    }

    private ObjectResult Refusal<T>(AZOAResult<T> result) => StatusCode(result.Code switch
    {
        AzoaErrorCodes.NotFound => StatusCodes.Status404NotFound,
        NodeAdminErrorCodes.EscalationRefused => StatusCodes.Status403Forbidden,
        NodeAdminErrorCodes.AuditUnavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    }, new { code = result.Code, message = result.Message });
}
