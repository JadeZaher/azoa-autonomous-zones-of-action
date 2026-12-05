// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// User-scoped KYC endpoints. Mirrors <c>ActionGraphBundleController</c>: the
/// authenticated user (claim-sourced) is authoritative; any UserId on a
/// request body is ignored, and there is no <c>{userId}</c> in any route (so
/// a per-id status lookup IDOR cannot exist — the user comes from the token).
/// The manager's <see cref="KycAuthorizationError"/> message prefixes are
/// translated to 403/404 by <see cref="TranslateResult{T}"/>.
/// </summary>
[ApiController]
[Route("api/kyc")]
[Authorize]
public sealed class KycController : ControllerBase
{
    private readonly IKycManager _manager;
    private readonly IOperatorAttestationReader? _attestations;
    private readonly IPlatformInviteAttestationReader? _inviteAttestations;
    private readonly IRealValueKycGate? _valueGate;
    private readonly IKycGateDiagnostics? _diagnostics;

    public KycController(IKycManager manager, IOperatorAttestationReader? attestations = null,
        IPlatformInviteAttestationReader? inviteAttestations = null, IRealValueKycGate? valueGate = null,
        IKycGateDiagnostics? diagnostics = null)
    {
        _valueGate = valueGate;
        _diagnostics = diagnostics;
        _inviteAttestations = inviteAttestations;
        _manager = manager;
        _attestations = attestations;
    }

    /// <summary>Begins or resumes the caller's own (first-party) hosted verification.</summary>
    [HttpPost("session")]
    [Authorize(Policy = "FirstPartyLogin")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<KycSessionStartModel>>> BeginSession(CancellationToken ct)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();
        if (User.GetActingTenantId() is not null) return Forbid();

        var result = await _manager.BeginAsync(userId.Value, ct);
        return TranslateResult(result);
    }

    /// <summary>Re-fetches the provider's authoritative result for the caller's open attempt, then returns status.</summary>
    [HttpPost("refresh")]
    [Authorize(Policy = "FirstPartyLogin")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<KycSubmissionModel>>> Refresh(CancellationToken ct)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();
        if (User.GetActingTenantId() is not null) return Forbid();

        var result = await _manager.RefreshAsync(userId.Value, ct);
        return TranslateResult(result);
    }

    [HttpPost("submit")]
    [Authorize(Policy = "FirstPartyLogin")]
    [RequestSizeLimit(KycDocumentRequestLimits.MaxRequestBodyBytes)]
    public async Task<ActionResult<AZOAResult<KycSubmissionModel>>> Submit([FromBody] SubmitKycModel model, CancellationToken ct)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();
        if (User.GetActingTenantId() is not null) return Forbid();

        var result = await _manager.SubmitAsync(model, userId.Value, ct);
        return TranslateResult(result);
    }

    [HttpGet("status")]
    [Authorize(Policy = "FirstPartyLogin")]
    public async Task<ActionResult<AZOAResult<KycSubmissionModel>>> GetStatus(CancellationToken ct)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();
        if (User.GetActingTenantId() is not null) return Forbid();

        var result = await _manager.GetStatusAsync(userId.Value, ct);
        return TranslateResult(result);
    }

    /// <summary>Returns the latest authoritative status without KYC documents or provider data.</summary>
    [HttpGet("status/summary")]
    public async Task<ActionResult<AZOAResult<KycStatusSummaryResponse>>> GetStatusSummary(CancellationToken ct)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();

        if ((IsApiKeyPrincipal() || User.GetActingTenantId() is not null)
            && !User.HasScope(AzoaScopes.KycRead))
            return StatusCode(
                StatusCodes.Status403Forbidden,
                AZOAResult<KycStatusSummaryResponse>.FailureWithCode(
                    $"Caller lacks the '{AzoaScopes.KycRead}' scope.",
                    AzoaErrorCodes.Forbidden));

        // A delegated (acting-tenant) caller reads the tenant-scoped attempt, never the user's first-party one.
        var actingTenant = User.GetActingTenantId();
        var result = actingTenant is { } tenantId
            ? await _manager.GetStatusAsync(userId.Value, tenantId, ct)
            : await _manager.GetStatusAsync(userId.Value, ct);
        var shown = await DescribeAsync(userId.Value, actingTenant, result, ct);
        if (shown is null)
            return BadRequest(AZOAResult<KycStatusSummaryResponse>.Failure(result.Message ?? "KYC status could not be loaded."));
        // isVerified is the value gate's answer for this scope, never a second opinion; see Controllers/AGENTS.md §kyc-summary.
        return Ok(AZOAResult<KycStatusSummaryResponse>.Success(Reconcile(shown, await GateAllowsAsync(userId.Value, actingTenant, ct))));
    }

    /// <summary>What the summary shows before the gate verdict is applied; null when the status could not be loaded.</summary>
    private async Task<KycStatusSummaryResponse?> DescribeAsync(Guid userId, Guid? actingTenant, AZOAResult<KycSubmissionModel> result, CancellationToken ct)
    {
        // First-party only: a delegated tenant read never learns about the user's invitation state.
        var awaitingProof = actingTenant is null && _inviteAttestations is not null
            && await _inviteAttestations.IsAwaitingEmailProofAsync(userId, ct);
        var vendorVerified = !result.IsError && result.Result!.Status == KycStatus.APPROVED;
        // Testing-only operator attestation: reported as such, and only when no vendor approval exists.
        var attestation = !vendorVerified && _attestations is not null
            ? await _attestations.GetLiveAsync(AttestationKinds.Kyc, userId, ct)
            : null;
        // Invite-granted verification (Services/PlatformInvitations/AGENTS.md §gate): never over a vendor APPROVED or REJECTED verdict.
        var invited = attestation is null && !vendorVerified && actingTenant is null && _inviteAttestations is not null
            && await _inviteAttestations.IsUsableAsync(userId, null, ct);
        if (invited)
            return new KycStatusSummaryResponse
            {
                HasSubmission = !result.IsError,
                IsVerified = true,
                Status = KycStatus.APPROVED.ToString(),
                Source = InvitationSource,
                AwaitingEmailProof = awaitingProof,
            };
        if (result.IsError)
        {
            if (result.Message?.StartsWith(KycAuthorizationError.NotFound, StringComparison.Ordinal) != true)
                return null;
            return attestation is null
                ? new KycStatusSummaryResponse { AwaitingEmailProof = awaitingProof }
                : AttestedSummary(attestation, null, awaitingProof);
        }

        var submission = result.Result!;
        if (attestation is not null)
            return AttestedSummary(attestation, submission, awaitingProof);
        return new KycStatusSummaryResponse
        {
            HasSubmission = true,
            IsVerified = vendorVerified,
            Status = submission.Status.ToString(),
            SubmittedAt = submission.SubmittedAt,
            UpdatedAt = submission.ModifiedDate ?? submission.SubmittedAt,
            ExpiresAt = submission.ExpiresAt,
            Source = vendorVerified ? VerificationSources.Vendor : null,
            AwaitingEmailProof = awaitingProof,
        };
    }

    /// <summary>First-party: the risk-hold-wrapped value gate. Delegated: the KYC verdict within the caller's scope. Absent = closed.</summary>
    private async Task<bool> GateAllowsAsync(Guid userId, Guid? actingTenant, CancellationToken ct)
    {
        // Delegated (acting tenant or API key): the KYC verdict in that scope only; no user-global reversal flag and, for a tenant,
        // no node-scope screening. See Controllers/AGENTS.md §kyc-summary.
        if (actingTenant is not null || IsApiKeyPrincipal())
            return _diagnostics is not null
                && (await _diagnostics.DiagnoseKycAsync(userId, actingTenant, includeNodeScopeHolds: actingTenant is null, ct)).Allowed;
        return _valueGate is not null && !(await _valueGate.RequireCurrentApprovalAsync(userId, ct)).IsError;
    }

    /// <summary>
    /// Makes <c>isVerified</c> equal the gate verdict. A refused claim of verification becomes a neutral <c>IN_REVIEW</c> with no
    /// source or reason (no tipping-off, and no screening signal crosses scopes); only operators see why.
    /// </summary>
    private static KycStatusSummaryResponse Reconcile(KycStatusSummaryResponse shown, bool allowed) => (shown.IsVerified, allowed) switch
    {
        (true, false) => new KycStatusSummaryResponse
        {
            HasSubmission = shown.HasSubmission,
            IsVerified = false,
            Status = KycStatus.IN_REVIEW.ToString(),
            AwaitingEmailProof = shown.AwaitingEmailProof,
        },
        (false, true) => new KycStatusSummaryResponse
        {
            HasSubmission = shown.HasSubmission,
            IsVerified = true,
            Status = KycStatus.APPROVED.ToString(),
            AwaitingEmailProof = shown.AwaitingEmailProof,
        },
        _ => shown,
    };

    /// <summary>Summary <c>source</c> for invite-granted verification.</summary>
    public const string InvitationSource = "invitation";

    private static KycStatusSummaryResponse AttestedSummary(LiveOperatorAttestation attestation, KycSubmissionModel? vendorSubmission, bool awaitingProof)
        => new()
        {
            HasSubmission = vendorSubmission is not null,
            IsVerified = true,
            Status = KycStatus.APPROVED.ToString(),
            SubmittedAt = vendorSubmission?.SubmittedAt,
            UpdatedAt = attestation.AttestedAt.UtcDateTime,
            ExpiresAt = attestation.ExpiresAt.UtcDateTime,
            Source = attestation.Source,
            AttestedInTestPosture = true,
            AwaitingEmailProof = awaitingProof,
        };

    [HttpGet("{id:guid}")]
    [Authorize(Policy = "FirstPartyLogin")]
    public async Task<ActionResult<AZOAResult<KycSubmissionModel>>> GetById(Guid id, CancellationToken ct)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();
        if (User.GetActingTenantId() is not null) return Forbid();

        var result = await _manager.GetByIdAsync(id, userId.Value, ct);
        return TranslateResult(result);
    }

    [HttpGet("{id:guid}/documents")]
    [Authorize(Policy = "FirstPartyLogin")]
    public async Task<ActionResult<AZOAResult<IEnumerable<KycDocumentModel>>>> GetDocuments(Guid id, CancellationToken ct)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();
        if (User.GetActingTenantId() is not null) return Forbid();

        var result = await _manager.ListDocumentsAsync(id, userId.Value, ct);
        return TranslateResult(result);
    }

    // ── Admin surface (gated behind the Operator policy, see class remarks) ────

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Maps the manager's message-prefix discriminator to the right HTTP status:
    /// Forbidden-prefix → 403, NotFound-prefix → 404, any other error → 400.
    /// </summary>
    private ActionResult<AZOAResult<T>> TranslateResult<T>(AZOAResult<T> result)
    {
        if (!result.IsError) return Ok(result);

        if (result.Message?.StartsWith(KycAuthorizationError.Forbidden, StringComparison.Ordinal) == true)
            return StatusCode(StatusCodes.Status403Forbidden, result);

        if (result.Message?.StartsWith(KycAuthorizationError.NotFound, StringComparison.Ordinal) == true)
            return NotFound(result);

        if (result.Code == AzoaErrorCodes.Conflict)
            return Conflict(result);

        if (result.Code == AzoaErrorCodes.OperationNotAllowed)
        {
            if (result.RetryAfterSeconds is > 0)
                Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status429TooManyRequests, result);
        }

        if (result.Code == AzoaErrorCodes.DependencyUnavailable)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, result);

        return BadRequest(result);
    }

    private Guid? GetUserIdFromClaims()
    {
        var sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                 ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(sub, out var id) ? id : null;
    }

    private bool IsApiKeyPrincipal()
        => string.Equals(
            User.FindFirst("AuthMethod")?.Value,
            "ApiKey",
            StringComparison.OrdinalIgnoreCase);
}
