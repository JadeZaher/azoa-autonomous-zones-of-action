// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client.Query;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Kyc;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Provider-withdrawn hosted approvals; see Services/Kyc/AGENTS.md §approval-revocation.</summary>
public sealed partial class SurrealKycStore : IKycHostedRevocationStore
{
    /// <inheritdoc/>
    public async Task<AZOAResult<KycSubmission>> TryRevokeHostedApprovalAsync(
        KycSubmission expected, KycStatus status, DateTimeOffset now, string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Status != KycStatus.APPROVED || status is not (KycStatus.REJECTED or KycStatus.EXPIRED)
            || string.IsNullOrWhiteSpace(expected.ProviderSessionId))
            return AZOAResult<KycSubmission>.Success(null!);

        var mutation = SurrealWriter.UpdateOnly<KycSubmission>(expected.Id)
            .Where(row => row.ProviderSessionId == expected.ProviderSessionId && row.Status == KycStatus.APPROVED)
            .Set(row => row.Status, status)
            .Set(row => row.RejectionReason, reason)
            .Set(row => row.ExpiresAt, (DateTimeOffset?)now)
            .Set(row => row.ModifiedDate, (DateTimeOffset?)now);
        mutation = expected.ModifiedDate is null
            ? mutation.Where(row => row.ModifiedDate == null)
            : mutation.Where(row => row.ModifiedDate == expected.ModifiedDate);
        var response = await KycEvidenceFence.ExecuteAsync(_executor,
            KycEvidenceFence.Mutation(expected.UserId, expected.TenantId, mutation.Build()), ct);
        var row = response.GetValues<KycSubmission>(2).SingleOrDefault();
        return AZOAResult<KycSubmission>.Success(row is null ? null! : FromStorage(row));
    }
}
