// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Services.Kyc;

/// <summary>A hosted provider that can report, after completion, that its identity approval no longer stands.</summary>
public interface IHostedPostCompletionStatus
{
    /// <summary>REJECTED (revoked) or EXPIRED when the provider withdrew the approval; null when it still stands.</summary>
    Task<AZOAResult<KycStatus?>> FetchPostCompletionRevocationAsync(string providerSessionId, CancellationToken ct = default);
}

/// <summary>Withdraws a completed hosted KYC approval through the submission's own state machine. See Services/Kyc/AGENTS.md §approval-revocation.</summary>
public interface IKycHostedRevocation
{
    /// <summary>Success(true) when this call withdrew the approval, Success(false) when it was already not approved.</summary>
    Task<AZOAResult<bool>> RevokeApprovalAsync(HostedSession session, KycStatus status, string reason, CancellationToken ct = default);
}

/// <summary>CAS for withdrawing an APPROVED hosted submission; a changed row returns null.</summary>
public interface IKycHostedRevocationStore
{
    Task<AZOAResult<KycSubmission>> TryRevokeHostedApprovalAsync(
        KycSubmission expected, KycStatus status, DateTimeOffset now, string reason, CancellationToken ct = default);
}
