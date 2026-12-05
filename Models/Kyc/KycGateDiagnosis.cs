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
    public const string StoreUnreadable = "store-unreadable";
    public const string ReversalRiskHold = "reversal-risk-hold";
}

/// <summary>
/// One value-gate verdict and why, in two layers: the KYC evaluation and the reversal risk hold that wraps it on every money route.
/// <see cref="HoldCause"/>, <see cref="HeldSource"/> and the risk layer are operator-only.
/// </summary>
/// <param name="Allowed">What every money route answers for this (user, scope): the KYC layer allows and no risk hold applies.</param>
/// <param name="Factor">A <see cref="KycGateFactors"/> value: <c>reversal-risk-hold</c> when that layer refuses, else <see cref="KycFactor"/>.</param>
/// <param name="HeldSource">With an AML hold: the verification the hold blocks (vendor-approved / operator-attestation / invite-attestation).</param>
/// <param name="HoldCause">With an AML hold: an <c>AmlHoldCauses</c> value.</param>
/// <param name="KycAllowed">The KYC layer alone.</param>
/// <param name="KycFactor">The KYC layer's deciding factor.</param>
/// <param name="ReversalRiskHold">True when an unresolved reversal flag (or an unreadable reversal ledger) refuses the money routes.</param>
public sealed record KycGateDiagnosis(bool Allowed, string Factor, string? HeldSource, string? HoldCause,
    bool KycAllowed, string KycFactor, bool ReversalRiskHold)
{
    /// <summary>A KYC-layer verdict with no risk layer applied.</summary>
    public static KycGateDiagnosis Kyc(bool allowed, string factor, string? heldSource = null, string? holdCause = null)
        => new(allowed, factor, heldSource, holdCause, allowed, factor, false);

    /// <summary>This KYC verdict with the reversal risk layer applied on top.</summary>
    public KycGateDiagnosis WithRiskHold(bool held)
        => held ? this with { Allowed = false, Factor = KycGateFactors.ReversalRiskHold, ReversalRiskHold = true } : this;
}
