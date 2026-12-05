namespace AZOA.WebAPI.Models.Kyc;

/// <summary>The deciding factor of one KYC gate evaluation; see <c>Services/Kyc/AGENTS.md</c> §gate-diagnosis.</summary>
public static class KycGateFactors
{
    public const string VendorApproved = "vendor-approved";
    public const string OperatorAttestation = "operator-attestation";
    public const string InviteAttestation = "invite-attestation";
    public const string AmlHold = "aml-hold";
    public const string VendorRejected = "vendor-rejected";
    public const string NoVerification = "no-verification";
}

/// <summary>
/// One KYC gate verdict and why. <see cref="HoldCause"/> and <see cref="HeldSource"/> are operator-only.
/// </summary>
/// <param name="Allowed">What every KYC gate entry point answers for this (user, tenant scope).</param>
/// <param name="Factor">A <see cref="KycGateFactors"/> value.</param>
/// <param name="HeldSource">With an AML hold: the verification the hold blocks (vendor-approved / operator-attestation / invite-attestation).</param>
/// <param name="HoldCause">With an AML hold: an <c>AmlHoldCauses</c> value.</param>
public sealed record KycGateDiagnosis(bool Allowed, string Factor, string? HeldSource = null, string? HoldCause = null);
