using AZOA.WebAPI.Models.Kyc;

namespace AZOA.WebAPI.Interfaces.Managers;

/// <summary>Reads of the one KYC evaluation with its deciding factor; see <c>Services/Kyc/AGENTS.md</c> §gate-diagnosis.</summary>
public interface IKycGateDiagnostics
{
    /// <summary>The money routes' verdict (KYC layer plus the reversal risk hold), with both layers reported. Operator-only.</summary>
    Task<KycGateDiagnosis> DiagnoseAsync(Guid userId, Guid? tenantId, CancellationToken ct = default);

    /// <summary>
    /// The KYC layer alone. With <paramref name="includeNodeScopeHolds"/> false, AML holds are read only in <paramref name="tenantId"/>'s
    /// own scope (used for a delegated summary read, so no node-scope screening signal reaches a tenant).
    /// </summary>
    Task<KycGateDiagnosis> DiagnoseKycAsync(Guid userId, Guid? tenantId, bool includeNodeScopeHolds, CancellationToken ct = default);
}
