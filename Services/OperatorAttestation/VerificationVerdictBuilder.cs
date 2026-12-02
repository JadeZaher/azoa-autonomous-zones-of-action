using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Services.OperatorAttestation;

/// <summary>Builds the partner-facing verdict; vendor evidence wins, an attestation is reported as such and flagged when the node drops it.</summary>
public static class VerificationVerdictBuilder
{
    /// <summary>The identity verdict for a custodial member; null when the subject has no verdict at all.</summary>
    public static VerificationVerdict? ForKyc(TenantKycStatus kycStatus, KycSubmissionModel? vendor, OperatorAttestationReading? reading)
    {
        if (reading is { Honoured: true } honoured)
            return new VerificationVerdict
            {
                Status = "APPROVED",
                Level = "identity",
                Source = VerificationSources.OperatorAttested,
                VerifiedAt = honoured.Attestation.AttestedAt,
                ExpiresAt = honoured.Attestation.ExpiresAt,
                AttestedInTestPosture = true,
            };
        if (kycStatus != TenantKycStatus.Unknown)
            return new VerificationVerdict
            {
                Status = kycStatus switch
                {
                    TenantKycStatus.Approved => "APPROVED",
                    TenantKycStatus.UnderReview => "UNDER_REVIEW",
                    TenantKycStatus.Rejected => "REJECTED",
                    _ => "PENDING",
                },
                Level = kycStatus == TenantKycStatus.Approved ? "identity" : null,
                Source = VerificationSources.Vendor,
                VerifiedAt = kycStatus == TenantKycStatus.Approved && vendor?.ReviewedAt is { } reviewed
                    ? new DateTimeOffset(DateTime.SpecifyKind(reviewed, DateTimeKind.Utc))
                    : null,
                ExpiresAt = vendor?.ExpiresAt is { } expires
                    ? new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc))
                    : null,
            };
        return reading is null
            ? null
            : new VerificationVerdict
            {
                Status = "UNVERIFIED",
                Source = VerificationSources.OperatorAttested,
                VerifiedAt = reading.Attestation.AttestedAt,
                ExpiresAt = reading.Attestation.ExpiresAt,
            };
    }
}
