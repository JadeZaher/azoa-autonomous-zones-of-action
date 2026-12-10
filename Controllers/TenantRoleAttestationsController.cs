// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Oidc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// Non-financial Tier 1 ecosystem role attestations for opted-in tenant members (OIDC membership or live Participation/UserExplicit
/// consent). Never moves value and never invokes <c>IRealValueKycGate</c>; foreign or unlinked subjects return 404.
/// </summary>
[ApiController]
[Route("api/tenant/role-attestations")]
[Authorize(Policy = "TenantScope")]
[EnableRateLimiting("financial")]
public sealed class TenantRoleAttestationsController(ITenantRoleAttestationService attestations) : ControllerBase
{
    /// <summary>Idempotently issues or re-activates a non-financial ecosystem role attestation for a linked member.</summary>
    [HttpPost]
    public async Task<ActionResult<AZOAResult<TenantRoleAttestationResponse>>> Issue(
        [FromBody] IssueRoleAttestationRequest? request, CancellationToken ct)
    {
        if (AuthenticatedTenantKeyOwner() is not { } tenantId) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        var result = await attestations.IssueAsync(tenantId, request ?? new IssueRoleAttestationRequest(), ct);
        return Translate(result);
    }

    /// <summary>Lists role attestations issued by the authenticated tenant.</summary>
    [HttpGet]
    public async Task<ActionResult<AZOAResult<IReadOnlyList<TenantRoleAttestationResponse>>>> List(
        [FromQuery] Guid? recipientUserId,
        [FromQuery] string? scope,
        [FromQuery] bool activeOnly = true,
        CancellationToken ct = default)
    {
        if (AuthenticatedTenantKeyOwner() is not { } tenantId) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return Ok(await attestations.ListAsync(tenantId, recipientUserId, scope, activeOnly, ct));
    }

    /// <summary>Idempotently revokes an attestation issued by the authenticated tenant.</summary>
    [HttpPost("{attestationId}/revoke")]
    public async Task<ActionResult<AZOAResult<TenantRoleAttestationResponse>>> Revoke(
        string attestationId, [FromBody] RevokeRoleAttestationRequest? request, CancellationToken ct)
    {
        if (AuthenticatedTenantKeyOwner() is not { } tenantId) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return Translate(await attestations.RevokeAsync(tenantId, attestationId, request?.Reason, ct));
    }

    /// <summary>RESTful delete alias for revoking an attestation issued by the authenticated tenant.</summary>
    [HttpDelete("{attestationId}")]
    public async Task<ActionResult<AZOAResult<TenantRoleAttestationResponse>>> Delete(
        string attestationId, [FromQuery] string? reason, CancellationToken ct)
    {
        if (AuthenticatedTenantKeyOwner() is not { } tenantId) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return Translate(await attestations.RevokeAsync(tenantId, attestationId, reason, ct));
    }

    private ActionResult<AZOAResult<T>> Translate<T>(AZOAResult<T> result)
    {
        if (!result.IsError) return Ok(result);
        return result.Code switch
        {
            AzoaErrorCodes.NotFound => NotFound(result),
            AzoaErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, result),
            AzoaErrorCodes.Conflict => Conflict(result),
            _ => BadRequest(result),
        };
    }

    private Guid? AuthenticatedTenantKeyOwner()
    {
        if (!User.IsApiKey() || User.GetActingTenantId() is not null || AzoaClaims.IsChildCredential(User))
            return null;
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(sub, out var id) && id != Guid.Empty ? id : null;
    }
}
