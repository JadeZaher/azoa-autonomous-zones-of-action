// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.HostedSessions;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Services.Kyc;

/// <summary>What a provider's post-completion status means for the approval; see Services/Kyc/AGENTS.md §post-completion.</summary>
public enum KycPostCompletionAction
{
    /// <summary>The approval stands (includes an AML-caused decline: the AML stream shuts the gate).</summary>
    None,

    /// <summary>Identity withdrawn: APPROVED -> REJECTED.</summary>
    Revoke,

    /// <summary>The provider expired the KYC: APPROVED -> EXPIRED.</summary>
    Expire,

    /// <summary>Vendor re-review or unknown state: APPROVED -> IN_REVIEW (reversible).</summary>
    Suspend,

    /// <summary>The provider re-approved with the original checks: a vendor suspension is lifted.</summary>
    Restore,
}

/// <summary>One authoritative post-completion read: the identity action and the AML reports of the same decision.</summary>
public sealed record HostedPostCompletionRead(KycPostCompletionAction Action, string Reason, HostedSessionAmlEvidence Aml,
    HostedSessionSubjectAttributes? Subject = null, DateTimeOffset? EvidenceValidUntil = null)
{
    /// <summary>A copy with a different action (e.g. an unproven "None" failing closed to Suspend).</summary>
    public HostedPostCompletionRead As(KycPostCompletionAction action, string reason) => this with { Action = action, Reason = reason };
}

/// <summary>A hosted provider that re-reads a completed session's decision once per callback.</summary>
public interface IHostedPostCompletionStatus
{
    /// <summary>Error when the decision cannot be read or verified.</summary>
    Task<AZOAResult<HostedPostCompletionRead>> ReadPostCompletionAsync(string providerSessionId, CancellationToken ct = default);
}

/// <summary>Applies a post-completion action through the submission's own state machine. See Services/Kyc/AGENTS.md §approval-revocation.</summary>
public interface IKycHostedRevocation
{
    /// <summary>Success(true) when this call changed the submission, Success(false) when nothing applied.</summary>
    Task<AZOAResult<bool>> ApplyPostCompletionAsync(HostedSession session, HostedPostCompletionRead read, CancellationToken ct = default);
}

/// <summary>CAS transitions of a completed hosted submission; a changed row returns null.</summary>
public interface IKycHostedRevocationStore
{
    /// <summary>APPROVED or vendor-suspended -> REJECTED / EXPIRED, expiry now.</summary>
    Task<AZOAResult<KycSubmission>> TryRevokeHostedApprovalAsync(
        KycSubmission expected, AZOA.WebAPI.Models.Kyc.KycStatus status, DateTimeOffset now, string reason, CancellationToken ct = default);

    /// <summary>APPROVED -> IN_REVIEW with suspended_at / suspension_reason.</summary>
    Task<AZOAResult<KycSubmission>> TrySuspendHostedApprovalAsync(
        KycSubmission expected, DateTimeOffset now, string reason, CancellationToken ct = default);

    /// <summary>Vendor-suspended IN_REVIEW -> APPROVED, suspension cleared; never from any other state.</summary>
    Task<AZOAResult<KycSubmission>> TryRestoreHostedApprovalAsync(
        KycSubmission expected, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken ct = default);
}
