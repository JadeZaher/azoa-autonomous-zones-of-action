// SPDX-License-Identifier: UNLICENSED

using System.Text.Json.Nodes;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>
/// The exact money operation a person must approve on their device. <see cref="Tenant"/> is required and signed into the
/// digest: the caller derives it from the operation's own tenant, never from the request.
/// </summary>
public sealed record StepUpRequirement(
    Guid UserId,
    string Tenant,
    string ActionKind,
    string ResourceType,
    string ResourceId,
    string? AmountMinor,
    string? Currency,
    string Summary,
    JsonObject? Detail,
    string IdempotencyKey);

/// <summary>Outcome of <see cref="IStepUpGuard.RequireAsync"/>.</summary>
public enum StepUpGuardOutcome
{
    /// <summary>The operation may proceed (guard off, action not required, or a matching approval was just consumed).</summary>
    Allowed,

    /// <summary>The person has no enrolled device; fail closed.</summary>
    DeviceRequired,

    /// <summary>An approval exists or was created and must be approved on the device first.</summary>
    ApprovalRequired,

    /// <summary>The presented approval does not satisfy the requirement; one generic code, no detail.</summary>
    Refused,

    /// <summary>The detail is over 50 lines, over 64 KiB canonical, or not canonical-encodable; never truncated.</summary>
    DetailRejected,
}

/// <summary>Guard decision. Callers map every non-allowed outcome to HTTP 403 with <see cref="ToBody"/>.</summary>
public sealed record StepUpGuardResult(StepUpGuardOutcome Outcome, string? ApprovalId = null, DateTimeOffset? ExpiresAt = null,
    string? Digest = null)
{
    public static readonly StepUpGuardResult Allowed = new(StepUpGuardOutcome.Allowed);

    /// <summary>True only when the operation may proceed.</summary>
    public bool IsAllowed => Outcome == StepUpGuardOutcome.Allowed;

    /// <summary>The 403 body: <c>{ code: "STEP_UP_REQUIRED", approvalId }</c>, or <c>STEP_UP_DETAIL_REJECTED</c> for an unsignable detail.</summary>
    public StepUpRequiredBody ToBody() => new(
        Outcome == StepUpGuardOutcome.DetailRejected ? StepUpErrorCodes.DetailRejected : StepUpErrorCodes.StepUpRequired,
        ApprovalId, ExpiresAt);
}

/// <summary>JSON body of a step-up refusal; carries no amounts, device or user data.</summary>
public sealed record StepUpRequiredBody(string Code, string? ApprovalId, DateTimeOffset? ExpiresAt);

/// <summary>
/// Server-side gate for AZOA's own money operations. Runs after <c>IRealValueKycGate</c> and never replaces it.
/// The approval id travels in the <c>X-Azoa-StepUp-Approval</c> header (<see cref="StepUpErrorCodes.ApprovalHeader"/>).
/// </summary>
public interface IStepUpGuard
{
    /// <summary>
    /// Allows when the mode is off or the action is not required; otherwise requires an approved, unexpired approval whose
    /// user, action, resource, amount, currency and the SHA3-256 digest re-derived from <see cref="StepUpRequirement.Detail"/>
    /// all equal <paramref name="requirement"/>, consumed exactly once; a retry of the same request key against the already
    /// consumed approval is allowed again so the caller's idempotent admission can replay (any other request is refused). An allowed result carries that digest so the caller can
    /// re-derive it from what it is about to execute (identity-tenancy §13).
    /// </summary>
    Task<StepUpGuardResult> RequireAsync(StepUpRequirement requirement, string? approvalId, CancellationToken ct);
}
