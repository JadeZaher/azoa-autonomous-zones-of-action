namespace AZOA.WebAPI.Interfaces;

/// <summary>Invite-granted identity verification, honoured by the KYC gate in every posture; see <c>Services/PlatformInvitations/AGENTS.md</c> §gate.</summary>
public interface IPlatformInviteAttestationReader
{
    /// <summary>
    /// True when the user holds an unrevoked invite attestation AND their most recent decisive vendor verdict (APPROVED or REJECTED by
    /// stored status, in the given tenant lineage) is not REJECTED. Store faults bubble (the gate fails closed).
    /// </summary>
    Task<bool> IsUsableAsync(Guid userId, Guid? tenantId, CancellationToken ct = default);
}
