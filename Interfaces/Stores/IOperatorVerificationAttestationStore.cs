using AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Interfaces.Stores;

/// <summary>Operator KYC/KYB attestations and their append-only audit; see <c>Services/OperatorAttestation/AGENTS.md</c>.</summary>
public interface IOperatorVerificationAttestationStore
{
    /// <summary>Reads the current attestation row (live, expired or withdrawn) for a subject.</summary>
    Task<OperatorVerificationAttestation?> GetAsync(string kind, Guid subjectId, CancellationToken ct = default);

    /// <summary>Lists attestation rows, newest first, optionally for one kind.</summary>
    Task<IReadOnlyList<OperatorVerificationAttestation>> ListAsync(string? kind, CancellationToken ct = default);

    /// <summary>Creates (expected null) or re-attests (exact expected version) the row and its audit in one transaction; false means a concurrent writer won.</summary>
    Task<bool> TryAttestAsync(OperatorVerificationAttestation candidate, long? expectedVersion,
        OperatorVerificationAttestationAudit audit, CancellationToken ct = default);

    /// <summary>Marks the row withdrawn at the expected version, with its audit, in one transaction; false means a concurrent writer won.</summary>
    Task<bool> TryWithdrawAsync(OperatorVerificationAttestation current, string withdrawnBy, string reason,
        DateTimeOffset at, OperatorVerificationAttestationAudit audit, CancellationToken ct = default);

    /// <summary>Appends one audit row (used for refused attempts).</summary>
    Task AppendAuditAsync(OperatorVerificationAttestationAudit audit, CancellationToken ct = default);

    /// <summary>Lists audit rows, newest first.</summary>
    Task<IReadOnlyList<OperatorVerificationAttestationAudit>> ListAuditAsync(string? kind, Guid? subjectId, int limit, CancellationToken ct = default);
}
