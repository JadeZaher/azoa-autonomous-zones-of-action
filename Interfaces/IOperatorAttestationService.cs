using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Interfaces;

/// <summary>What the verification gates and status reads consume: only a currently honoured attestation.</summary>
public interface IOperatorAttestationReader
{
    /// <summary>
    /// The subject's attestation when the feature is enabled, the node is in a non-real-value posture,
    /// the row is not withdrawn and has not expired; otherwise null (fail closed). Store faults bubble.
    /// </summary>
    Task<LiveOperatorAttestation?> GetLiveAsync(string kind, Guid subjectId, CancellationToken ct = default);

    /// <summary>
    /// The subject's unwithdrawn, unexpired attestation with whether it is honoured now; null when none exists.
    /// Lets partner reads report a dropped attestation as such instead of silently hiding it.
    /// </summary>
    Task<OperatorAttestationReading?> ReadAsync(string kind, Guid subjectId, CancellationToken ct = default);
}

/// <summary>Operator-attested KYC/KYB for testing; see <c>Services/OperatorAttestation/AGENTS.md</c>.</summary>
public interface IOperatorAttestationService : IOperatorAttestationReader
{
    /// <summary>Marks the subject verified with source <c>operator-attested</c>; every outcome, refusals included, is audited.</summary>
    Task<AZOAResult<OperatorAttestationView>> AttestAsync(string kind, Guid subjectId, AttestVerificationRequest request,
        OperatorActor actor, CancellationToken ct = default);

    /// <summary>Withdraws the attestation without touching any vendor verification.</summary>
    Task<AZOAResult<OperatorAttestationView>> WithdrawAsync(string kind, Guid subjectId, WithdrawVerificationAttestationRequest request,
        OperatorActor actor, CancellationToken ct = default);

    /// <summary>One subject's attestation row; not found when none was ever made.</summary>
    Task<AZOAResult<OperatorAttestationView>> GetAsync(string kind, Guid subjectId, CancellationToken ct = default);

    /// <summary>All attestation rows (live, expired, withdrawn), newest first.</summary>
    Task<AZOAResult<IReadOnlyList<OperatorAttestationView>>> ListAsync(string? kind, CancellationToken ct = default);

    /// <summary>Audit rows, newest first.</summary>
    Task<AZOAResult<IReadOnlyList<OperatorAttestationAuditView>>> ListAuditAsync(string? kind, Guid? subjectId, int limit, CancellationToken ct = default);
}
