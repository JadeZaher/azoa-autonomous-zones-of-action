namespace AZOA.WebAPI.Models.OperatorAttestation;

/// <summary>Wire values of the verification source; <see cref="OperatorAttested"/> is a testing-only attestation, never vendor evidence.</summary>
public static class VerificationSources
{
    public const string Vendor = "vendor";
    public const string OperatorAttested = "operator-attested";
}

/// <summary>Attestation subject kinds.</summary>
public static class AttestationKinds
{
    public const string Kyc = "kyc";
    public const string Kyb = "kyb";

    public static bool IsKnown(string? kind) => kind is Kyc or Kyb;
}

/// <summary>Body of an attest request.</summary>
public sealed class AttestVerificationRequest
{
    /// <summary>Why the subject is being attested; 1-500 characters.</summary>
    public string? Reason { get; set; }

    /// <summary>Optional expiry; defaults to the node's default lifetime and may not exceed its maximum.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Optional optimistic-concurrency version of the existing attestation row.</summary>
    public long? ExpectedVersion { get; set; }
}

/// <summary>Body of a withdraw request.</summary>
public sealed class WithdrawVerificationAttestationRequest
{
    /// <summary>Why the attestation is withdrawn; 1-500 characters.</summary>
    public string? Reason { get; set; }

    /// <summary>Optional optimistic-concurrency version of the attestation row.</summary>
    public long? ExpectedVersion { get; set; }
}

/// <summary>An attestation row as operators see it; <see cref="Honoured"/> says whether gates accept it right now.</summary>
public sealed record OperatorAttestationView(
    string Kind,
    Guid SubjectId,
    string Source,
    string State,
    bool Honoured,
    string? NotHonouredReason,
    string Reason,
    string AttestedBy,
    DateTimeOffset AttestedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? WithdrawnAt,
    string? WithdrawnBy,
    string? WithdrawnReason,
    long Version,
    string Posture,
    bool TestingOnly,
    string Message);

/// <summary>One append-only audit row.</summary>
public sealed record OperatorAttestationAuditView(
    string Action,
    string Outcome,
    string? RefusalCode,
    string Kind,
    string SubjectId,
    string Actor,
    string? Reason,
    DateTimeOffset? ExpiresAt,
    string Posture,
    DateTimeOffset OccurredAt);

/// <summary>A currently honoured attestation, as the verification gates consume it.</summary>
public sealed record LiveOperatorAttestation(
    string Kind,
    Guid SubjectId,
    string Source,
    string AttestedBy,
    DateTimeOffset AttestedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// An unwithdrawn, unexpired attestation row and whether the node honours it right now
/// (<see cref="Honoured"/> is false when the feature is off or the node is in a real-value posture).
/// </summary>
public sealed record OperatorAttestationReading(LiveOperatorAttestation Attestation, bool Honoured);

/// <summary>
/// Tenant-safe verification verdict on partner reads. <see cref="AttestedInTestPosture"/> is true only for an
/// operator attestation the node is honouring in a non-real-value posture; no personal data is carried.
/// </summary>
public sealed class VerificationVerdict
{
    /// <summary><c>APPROVED</c>, <c>PENDING</c>, <c>REJECTED</c>, <c>UNDER_REVIEW</c> or <c>UNVERIFIED</c> (attestation not honoured).</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary><c>identity</c> for an approved KYC verdict; null otherwise.</summary>
    public string? Level { get; set; }

    /// <summary><see cref="VerificationSources.Vendor"/> or <see cref="VerificationSources.OperatorAttested"/>.</summary>
    public string Source { get; set; } = VerificationSources.Vendor;

    public DateTimeOffset? VerifiedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public bool AttestedInTestPosture { get; set; }
}
