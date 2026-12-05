using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.NodeAdmin;
using AZOA.WebAPI.Services.PlatformInvitations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>Anonymous invitation preview and node-admin acceptance; see <c>Services/PlatformInvitations/AGENTS.md</c> §routes.</summary>
[ApiController]
[Route("api/invitations")]
[AllowAnonymous]
public sealed class PlatformInvitationController(PlatformInvitationService invitations) : ControllerBase
{
    [HttpPost("preview")]
    [CredentialFreePublicEndpoint]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Preview([FromBody] PreviewPlatformInvitationRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var result = await invitations.PreviewAsync(request?.Token, ct);
        return result.IsError
            ? NotFound(new { code = PlatformInvitationErrorCodes.Invalid, message = result.Message })
            : Ok(result.Result);
    }

    /// <summary>Same envelope and codes as <c>POST /api/node-admin/enroll/start</c>, with 201 on success.</summary>
    [HttpPost("node-admin/accept")]
    [CredentialFreePublicEndpoint]
    [EnableRateLimiting("operator-login")]
    [RequestSizeLimit(8192)]
    public async Task<ActionResult<AZOAResult<NodeAdminEnrollStartView>>> AcceptNodeAdmin([FromBody] AcceptNodeAdminInvitationRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var result = await invitations.AcceptNodeAdminAsync(request ?? new AcceptNodeAdminInvitationRequest(), NodeAdminRequestInfo.From(HttpContext), ct);
        if (!result.IsError) return StatusCode(StatusCodes.Status201Created, result);
        return StatusCode(result.Code == PlatformInvitationErrorCodes.Invalid ? StatusCodes.Status403Forbidden : NodeAdminResults.StatusFor(result.Code), result);
    }
}
