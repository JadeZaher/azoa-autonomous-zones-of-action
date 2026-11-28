// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client.Query;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Kyc;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Post-completion transitions of hosted approvals; see Services/Kyc/AGENTS.md §approval-revocation.</summary>
public sealed partial class SurrealKycStore : IKycHostedRevocationStore
{
    /// <inheritdoc/>
    public Task<AZOAResult<KycSubmission>> TryRevokeHostedApprovalAsync(
        KycSubmission expected, KycStatus status, DateTimeOffset now, string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var suspended = expected is { Status: KycStatus.IN_REVIEW, SuspendedAt: not null };
        if (!(expected.Status == KycStatus.APPROVED || suspended) || status is not (KycStatus.REJECTED or KycStatus.EXPIRED))
            return Task.FromResult(AZOAResult<KycSubmission>.Success(null!));
        var mutation = Bound(expected).Set(row => row.Status, status).Set(row => row.RejectionReason, reason)
            .Set(row => row.ExpiresAt, (DateTimeOffset?)now).Set(row => row.ModifiedDate, (DateTimeOffset?)now);
        return ExecuteTransitionAsync(expected, mutation, ct);
    }

    /// <inheritdoc/>
    public Task<AZOAResult<KycSubmission>> TrySuspendHostedApprovalAsync(
        KycSubmission expected, DateTimeOffset now, string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        // From APPROVED, or re-reasoned while already vendor-suspended (expiry untouched either way: restore reuses it).
        if (expected.Status != KycStatus.APPROVED && expected is not { Status: KycStatus.IN_REVIEW, SuspendedAt: not null })
            return Task.FromResult(AZOAResult<KycSubmission>.Success(null!));
        var mutation = Bound(expected).Set(row => row.Status, KycStatus.IN_REVIEW).Set(row => row.SuspendedAt, (DateTimeOffset?)(expected.SuspendedAt ?? now))
            .Set(row => row.SuspensionReason, reason).Set(row => row.ModifiedDate, (DateTimeOffset?)now);
        return ExecuteTransitionAsync(expected, mutation, ct);
    }

    /// <inheritdoc/>
    public Task<AZOAResult<KycSubmission>> TryRestoreHostedApprovalAsync(KycSubmission expected, DateTimeOffset now, DateTimeOffset expiresAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected is not { Status: KycStatus.IN_REVIEW, SuspendedAt: not null }) return Task.FromResult(AZOAResult<KycSubmission>.Success(null!));
        var mutation = Bound(expected).Where(row => row.SuspendedAt != null).Set(row => row.Status, KycStatus.APPROVED)
            .Set(row => row.SuspendedAt, (DateTimeOffset?)null).Set(row => row.SuspensionReason, (string?)null)
            .Set(row => row.ExpiresAt, (DateTimeOffset?)expiresAt)
            .Set(row => row.ModifiedDate, (DateTimeOffset?)now);
        return ExecuteTransitionAsync(expected, mutation, ct);
    }

    // CAS on the observed row: same hosted session, same status, same modified date.
    private static TypedUpdateOnlyBuilder<KycSubmission> Bound(KycSubmission expected)
    {
        var mutation = SurrealWriter.UpdateOnly<KycSubmission>(expected.Id)
            .Where(row => row.ProviderSessionId == expected.ProviderSessionId && row.Status == expected.Status);
        return expected.ModifiedDate is null
            ? mutation.Where(row => row.ModifiedDate == null)
            : mutation.Where(row => row.ModifiedDate == expected.ModifiedDate);
    }

    private async Task<AZOAResult<KycSubmission>> ExecuteTransitionAsync(KycSubmission expected, TypedUpdateOnlyBuilder<KycSubmission> mutation, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expected.ProviderSessionId)) return AZOAResult<KycSubmission>.Success(null!);
        var response = await KycEvidenceFence.ExecuteAsync(_executor,
            KycEvidenceFence.Mutation(expected.UserId, expected.TenantId, mutation.Build()), ct);
        var row = response.GetValues<KycSubmission>(2).SingleOrDefault();
        return AZOAResult<KycSubmission>.Success(row is null ? null! : FromStorage(row));
    }
}
