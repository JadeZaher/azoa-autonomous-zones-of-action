// SPDX-License-Identifier: UNLICENSED

using System.Text.Json.Nodes;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>The exact money operation a person must approve on their device.</summary>
public sealed record StepUpRequirement(
    Guid UserId,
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
}

/// <summary>Guard decision. Callers map every non-allowed outcome to HTTP 403 with <see cref="ToBody"/>.</summary>
public sealed record StepUpGuardResult(StepUpGuardOutcome Outcome, string? ApprovalId = null, DateTimeOffset? ExpiresAt = null)
{
    public static readonly StepUpGuardResult Allowed = new(StepUpGuardOutcome.Allowed);

    /// <summary>True only when the operation may proceed.</summary>
    public bool IsAllowed => Outcome == StepUpGuardOutcome.Allowed;

    /// <summary>The 403 body: <c>{ code: "STEP_UP_REQUIRED", approvalId }</c>.</summary>
    public StepUpRequiredBody ToBody() => new(StepUpErrorCodes.StepUpRequired, ApprovalId, ExpiresAt);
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
    /// user, action, resource, amount and currency all equal <paramref name="requirement"/>, consumed exactly once.
    /// </summary>
    Task<StepUpGuardResult> RequireAsync(StepUpRequirement requirement, string? approvalId, CancellationToken ct);
}
