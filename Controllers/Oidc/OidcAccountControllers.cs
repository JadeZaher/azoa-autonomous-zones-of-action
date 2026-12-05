using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.Oidc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers.Oidc;

/// <summary>Session-bound OIDC routes: authorize completion, memberships, mailbox proof. First-party login only.</summary>
[ApiController]
[Authorize(Policy = "FirstPartyLogin")]
[EnableRateLimiting("financial")]
public sealed class OidcAccountController(
    IOidcAuthorizeService authorize, IOidcMembershipService memberships, IOidcEmailProofService emailProof,
    AZOA.WebAPI.Services.PlatformInvitations.PlatformInvitationService? invitations = null,
    AZOA.WebAPI.Interfaces.Stores.IUserStore? users = null) : ControllerBase
{
    [HttpGet("connect/authorize/{requestId}/context")]
    public async Task<IActionResult> Context(string requestId, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        return await authorize.GetContextAsync(requestId, userId, ct) is { } context
            ? Ok(context)
            : NotFound(new OidcErrorResponse { Error = OidcErrors.RequestExpired });
    }

    /// <summary>Mints the code and returns where to send the browser; the user comes from claims only.</summary>
    [HttpPost("connect/authorize/{requestId}/complete")]
    public async Task<IActionResult> Complete(string requestId, [FromBody] CompleteAuthorizeRequest body, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        long? authTime = long.TryParse(User.FindFirst(AzoaClaims.AuthTime)?.Value, out var seconds) ? seconds : null;
        return Respond(await authorize.CompleteAsync(requestId, new OidcSessionCaller(userId, authTime), body ?? new CompleteAuthorizeRequest(), ct));
    }

    /// <summary>User cancelled: returns the access_denied redirect.</summary>
    [HttpPost("connect/authorize/{requestId}/deny")]
    public async Task<IActionResult> Deny(string requestId, CancellationToken ct) => Respond(await authorize.DenyAsync(requestId, ct));

    [HttpGet("connect/account/memberships")]
    public async Task<IActionResult> Memberships(CancellationToken ct)
        => CallerId() is { } userId ? Ok(await memberships.ListAsync(userId, ct)) : Unauthorized();

    [HttpPut("connect/account/memberships/{tenantId}/sharing")]
    public async Task<IActionResult> Sharing(string tenantId, [FromBody] SharingRequest body, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        return NormalizeTenant(tenantId) is { } tenant && await memberships.SetSharingAsync(userId, tenant, body.ShareAzoaId, ct)
            ? NoContent()
            : NotFound();
    }

    /// <summary>Leave site: revokes this site's consent grants, client consent and issued access tokens.</summary>
    [HttpDelete("connect/account/memberships/{tenantId}")]
    public async Task<IActionResult> Leave(string tenantId, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        return NormalizeTenant(tenantId) is { } tenant && await memberships.LeaveAsync(User, userId, tenant, ct)
            ? NoContent()
            : NotFound();
    }

    [HttpPost("connect/account/email-proof")]
    public async Task<IActionResult> StartEmailProof(CancellationToken ct)
        => CallerId() is { } userId ? (await emailProof.StartAsync(userId, ct) ? Accepted() : BadRequest()) : Unauthorized();

    [HttpPost("connect/account/email-proof/confirm")]
    public async Task<IActionResult> ConfirmEmailProof([FromBody] EmailProofConfirmRequest body, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        if (!await emailProof.ConfirmAsync(userId, body.Code ?? string.Empty, ct)) return BadRequest(new OidcErrorResponse { Error = OidcErrors.InvalidGrant });
        // A proven address releases an email-bound invitation's withheld role/verification (Services/PlatformInvitations/AGENTS.md §email-binding).
        if (invitations is not null && users is not null && (await users.GetByIdAsync(userId, ct)).Result is { } user)
            await invitations.ApplyEmailProofAsync(userId, user.Email, ct);
        return NoContent();
    }

    private IActionResult Respond(OidcCompleteOutcome outcome)
        => outcome.RedirectUri is { } uri
            ? Ok(new RedirectResponse(uri))
            : StatusCode(outcome.Status, new OidcErrorResponse { Error = outcome.Error! });

    private Guid? CallerId()
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(sub, out var id) ? id : null;
    }

    private static string? NormalizeTenant(string tenantId) => Guid.TryParse(tenantId, out var id) ? id.ToString("N") : null;
}

/// <summary>Operator surface: signing-key rotation and client registry. Mutations need a recent operator session.</summary>
[ApiController]
[Route("api/admin/oidc")]
[Authorize(Policy = "Operator")]
public sealed class OidcAdminController(IOidcSigningKeyService keys, IOidcClientRegistry registry) : ControllerBase
{
    [HttpPost("keys/rotate")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    public async Task<IActionResult> Rotate(CancellationToken ct)
        => Ok(new RotateKeysResponse(
            await keys.RotateAsync(IOidcSigningKeyService.PurposeOidc, ct),
            await keys.RotateAsync(IOidcSigningKeyService.PurposeWebhook, ct)));

    [HttpPost("clients")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    public async Task<IActionResult> Register([FromBody] RegisterClientRequest body, CancellationToken ct)
    {
        var result = await registry.RegisterAsync(body, ct);
        Response.Headers.CacheControl = "no-store";
        return result.IsError ? BadRequest(new OidcErrorResponse { Error = OidcErrors.InvalidRequest, ErrorDescription = result.Message }) : Ok(result.Result);
    }

    [HttpPost("clients/{clientId}/retire")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    public async Task<IActionResult> Retire(string clientId, CancellationToken ct)
        => await registry.RetireAsync(clientId, ct) ? NoContent() : NotFound();

    [HttpGet("clients")]
    public async Task<IActionResult> List(CancellationToken ct) => Ok(await registry.ListAsync(ct));
}
