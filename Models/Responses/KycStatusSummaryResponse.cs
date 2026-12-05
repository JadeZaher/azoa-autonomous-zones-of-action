namespace AZOA.WebAPI.Models.Responses;

/// <summary>Minimal KYC state projection for user profiles and consented tenants.</summary>
public sealed class KycStatusSummaryResponse
{
    public bool HasSubmission { get; init; }
    public bool IsVerified { get; init; }
    public string? Status { get; init; }
    public DateTime? SubmittedAt { get; init; }
    public DateTime? UpdatedAt { get; init; }
    public DateTime? ExpiresAt { get; init; }

    /// <summary><c>vendor</c>, <c>invitation</c> or <c>operator-attested</c> (testing only) when verified; null otherwise.</summary>
    public string? Source { get; init; }

    /// <summary>True when <see cref="IsVerified"/> rests on a testing-only operator attestation, never vendor evidence.</summary>
    public bool AttestedInTestPosture { get; init; }

    /// <summary>True while an email-bound invitation's grants wait on the mailbox proof; the app routes to /confirm-email.</summary>
    public bool AwaitingEmailProof { get; init; }

    /// <summary>True when an invite or operator attestation is held by an open or unreadable AML review: every KYC gate refuses until an operator clears it.</summary>
    public bool AmlHold { get; init; }
}
