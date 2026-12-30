// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Commerce.Payees;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// Commerce payee lifecycle: partner invitation/readiness projection and strictly first-party
/// account-holder acceptance and hosted onboarding link creation.
/// </summary>
[ApiController]
[Authorize]
[Route("api/commerce")]
public sealed class CommercePayeesController(CommercePayeeService payees) : ControllerBase
{
    /// <summary>Partner-initiated payee invite. Always starts <c>invited</c> with no connected account attached.</summary>
    [HttpPost("sub-products/{subProductId}/payees")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(16384)]
    [ProducesResponseType(typeof(AZOAResult<CommercePayeePartnerView>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<CommercePayeePartnerView>>> Invite(
        string subProductId,
        [FromBody] CommercePayeeInviteRequest request,
        CancellationToken ct)
    {
        var refusal = await AuthorizePartnerAsync<CommercePayeePartnerView>(subProductId, isMutation: true, ct);
        if (refusal is not null)
            return refusal;

        var result = await payees.InviteAsync(subProductId, request, ct);
        return result.IsError ? Map(result) : Ok(result);
    }

    /// <summary>Partner-safe read-by-subject lookup scoped to <paramref name="subProductId"/>; never mutates or creates.</summary>
    [HttpGet("sub-products/{subProductId}/payees/by-subject")]
    [ProducesResponseType(typeof(AZOAResult<CommercePayeePartnerView>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<CommercePayeePartnerView>>> GetPartnerViewBySubject(
        string subProductId,
        [FromQuery] string subject,
        [FromQuery] string kind,
        [FromQuery] string environment,
        CancellationToken ct)
    {
        var refusal = await AuthorizePartnerAsync<CommercePayeePartnerView>(subProductId, isMutation: false, ct);
        if (refusal is not null)
            return refusal;

        var result = await payees.GetPartnerViewBySubjectAsync(subProductId, subject, kind, environment, ct);
        return result.IsError ? Map(result) : Ok(result);
    }

    /// <summary>Partner-safe status and readiness projection for one payee scoped to <paramref name="subProductId"/>.</summary>
    [HttpGet("sub-products/{subProductId}/payees/{payeeId}")]
    [ProducesResponseType(typeof(AZOAResult<CommercePayeePartnerView>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<CommercePayeePartnerView>>> GetPartnerView(
        string subProductId,
        string payeeId,
        CancellationToken ct)
    {
        var refusal = await AuthorizePartnerAsync<CommercePayeePartnerView>(subProductId, isMutation: false, ct);
        if (refusal is not null)
            return refusal;

        var result = await payees.GetPartnerViewAsync(subProductId, payeeId, ct);
        return result.IsError ? Map(result) : Ok(result);
    }

    /// <summary>First-party account-holder acceptance: creates/links the connected account and activates the payee.</summary>
    [HttpPost("payees/{payeeId}/accept")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(16384)]
    [ProducesResponseType(typeof(AZOAResult<CommercePayeeAcceptView>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<CommercePayeeAcceptView>>> Accept(
        string payeeId,
        CancellationToken ct,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AcceptCommercePayeeRequest? request = null)
    {
        var isApiKey = User.IsApiKey();
        var isDelegated = AzoaClaims.IsChildCredential(User) || User.GetActingTenantId() is not null;
        if (isApiKey || isDelegated || !User.IsFirstPartyLogin())
            return StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                    "Only the account holder may accept a payee invitation.",
                    CommercePayeeService.AccountHolderRequiredCode));

        var callerUserId = GetCallerSubject();
        if (callerUserId is null)
            return Unauthorized(AZOAResult<CommercePayeeAcceptView>.FailureWithCode(
                "Invalid token.", AzoaErrorCodes.Forbidden));

        var result = await payees.AcceptAsync(payeeId, callerUserId, isApiKey, isDelegated, ct, request?.ClaimToken);
        return result.IsError ? Map(result) : Ok(result);
    }

    /// <summary>First-party hosted onboarding link for an active payee. Never returned to partner API keys.</summary>
    [HttpPost("payees/{payeeId}/onboarding-link")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(16384)]
    [ProducesResponseType(typeof(AZOAResult<CommercePayeeOnboardingLinkView>), StatusCodes.Status200OK)]
    public async Task<ActionResult<AZOAResult<CommercePayeeOnboardingLinkView>>> CreateOnboardingLink(
        string payeeId,
        [FromBody] CommercePayeeOnboardingLinkRequest request,
        CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";

        var isApiKey = User.IsApiKey();
        var isDelegated = AzoaClaims.IsChildCredential(User) || User.GetActingTenantId() is not null;
        if (isApiKey || isDelegated || !User.IsFirstPartyLogin())
            return StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(
                    "Only the account holder may request an onboarding link.",
                    CommercePayeeService.AccountHolderRequiredCode));

        var callerUserId = GetCallerSubject();
        if (callerUserId is null)
            return Unauthorized(AZOAResult<CommercePayeeOnboardingLinkView>.FailureWithCode(
                "Invalid token.", AzoaErrorCodes.Forbidden));

        var result = await payees.CreateOnboardingLinkAsync(payeeId, callerUserId, isApiKey, isDelegated, request, ct);
        return result.IsError ? Map(result) : Ok(result);
    }

    private async Task<ActionResult<AZOAResult<T>>?> AuthorizePartnerAsync<T>(string subProductId, bool isMutation, CancellationToken ct)
    {
        if (OperatorActorResolver.Resolve(HttpContext) is not null)
        {
            var operatorSubProduct = await payees.GetSubProductStateAsync(subProductId, ct);
            if (operatorSubProduct is null || string.Equals(operatorSubProduct.State, "offboarded", StringComparison.OrdinalIgnoreCase))
                return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));

            if (isMutation && IsLifecycleUnavailable(operatorSubProduct))
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    AZOAResult<T>.FailureWithCode(
                        "Sub-product is frozen, offboarding, or circuit-open; payee mutations are refused.",
                        AzoaErrorCodes.DependencyUnavailable));

            return null;
        }

        if (!User.IsApiKey())
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<T>.FailureWithCode("Partner API key or operator session required.", AzoaErrorCodes.Forbidden));
        }

        if (!ProvisioningScopeGate.HasProvisioningScope(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<T>.FailureWithCode(
                    $"Caller lacks the '{ProvisioningScopeGate.Scope}' scope required for partner payee operations.",
                    AzoaErrorCodes.Forbidden));
        }

        var callerSubject = GetCallerSubject();
        if (callerSubject is null)
        {
            return Unauthorized(AZOAResult<T>.FailureWithCode("Invalid token.", AzoaErrorCodes.Forbidden));
        }

        var claimedTenantId = User.GetActingTenantId();
        if (claimedTenantId is { } acting && !CommercePayeeService.SubjectMatches(acting.ToString("D"), callerSubject))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                AZOAResult<T>.FailureWithCode("The principal names two different acting tenants.", AzoaErrorCodes.Forbidden));
        }

        var subProductState = await payees.GetSubProductStateAsync(subProductId, ct);
        if (subProductState is null
            || string.Equals(subProductState.State, "offboarded", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(subProductState.IdentityTenantId))
        {
            return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
        }

        if (Guid.TryParse(subProductState.IdentityTenantId, out var ownerTenantId) && ownerTenantId != Guid.Empty)
        {
            var decision = TenantAuthorityResolver.Resolve(User, ownerTenantId, ProvisioningScopeGate.Scope);
            if (decision is TenantAuthorityDecision.Denied)
                return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
        }
        else if (!CommercePayeeService.SubjectMatches(callerSubject, subProductState.IdentityTenantId))
        {
            return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
        }

        if (isMutation && IsLifecycleUnavailable(subProductState))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                AZOAResult<T>.FailureWithCode(
                    "Sub-product is frozen, offboarding, or circuit-open; payee mutations are refused.",
                    AzoaErrorCodes.DependencyUnavailable));

        return null;
    }

    private static bool IsLifecycleUnavailable(AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce.SubProductState subProduct) =>
        string.Equals(subProduct.State, "frozen", StringComparison.OrdinalIgnoreCase)
        || string.Equals(subProduct.State, "offboarding", StringComparison.OrdinalIgnoreCase)
        || string.Equals(subProduct.Circuit, "open", StringComparison.OrdinalIgnoreCase);

    private string? GetCallerSubject()
    {
        var subject = User.FindFirst("UserId")?.Value
                      ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                      ?? User.FindFirst("sub")?.Value;
        return string.IsNullOrWhiteSpace(subject) ? null : subject.Trim();
    }

    private ActionResult<AZOAResult<T>> Map<T>(AZOAResult<T> result) => result.Code switch
    {
        CommercePayeeService.AccountHolderRequiredCode => StatusCode(StatusCodes.Status403Forbidden, result),
        AzoaErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, result),
        AzoaErrorCodes.NotFound => NotFound(result),
        AzoaErrorCodes.Conflict => Conflict(result),
        AzoaErrorCodes.DependencyUnavailable => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
        _ => BadRequest(result),
    };
}
