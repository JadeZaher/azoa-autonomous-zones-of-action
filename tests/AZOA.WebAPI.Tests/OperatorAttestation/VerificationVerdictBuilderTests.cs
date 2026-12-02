using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.OperatorAttestation;
using FluentAssertions;
using Xunit;

namespace AZOA.WebAPI.Tests.OperatorAttestation;

/// <summary>What a partner reads as the verdict: provenance is never lost and a dropped attestation is never "in test posture".</summary>
public class VerificationVerdictBuilderTests
{
    private static OperatorAttestationReading Reading(bool honoured) => new(
        new LiveOperatorAttestation("kyc", Guid.NewGuid(), VerificationSources.OperatorAttested, "legacy-operator",
            DateTimeOffset.Parse("2026-12-01T10:00:00Z"), DateTimeOffset.Parse("2026-12-31T10:00:00Z")),
        honoured);

    [Fact]
    public void A_subject_with_no_verdict_reads_null()
        => VerificationVerdictBuilder.ForKyc(TenantKycStatus.Unknown, null, null).Should().BeNull();

    [Fact]
    public void A_vendor_approval_reads_as_vendor_and_never_in_test_posture()
    {
        var verdict = VerificationVerdictBuilder.ForKyc(TenantKycStatus.Approved,
            new KycSubmissionModel { ReviewedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), ExpiresAt = new DateTime(2027, 11, 1, 0, 0, 0, DateTimeKind.Utc) },
            null)!;

        verdict.Source.Should().Be(VerificationSources.Vendor);
        verdict.Status.Should().Be("APPROVED");
        verdict.AttestedInTestPosture.Should().BeFalse();
        verdict.VerifiedAt.Should().Be(DateTimeOffset.Parse("2026-11-01T00:00:00Z"));
    }

    [Fact]
    public void An_honoured_attestation_reads_as_operator_attested_in_test_posture()
    {
        var verdict = VerificationVerdictBuilder.ForKyc(TenantKycStatus.Approved, null, Reading(honoured: true))!;

        verdict.Source.Should().Be(VerificationSources.OperatorAttested);
        verdict.AttestedInTestPosture.Should().BeTrue();
        verdict.ExpiresAt.Should().Be(DateTimeOffset.Parse("2026-12-31T10:00:00Z"));
    }

    [Fact]
    public void A_dropped_attestation_is_unverified_and_not_in_test_posture()
    {
        var verdict = VerificationVerdictBuilder.ForKyc(TenantKycStatus.Unknown, null, Reading(honoured: false))!;

        verdict.Status.Should().Be("UNVERIFIED");
        verdict.Source.Should().Be(VerificationSources.OperatorAttested);
        verdict.AttestedInTestPosture.Should().BeFalse();
    }
}
