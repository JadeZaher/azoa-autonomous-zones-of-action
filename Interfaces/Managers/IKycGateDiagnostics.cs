using AZOA.WebAPI.Models.Kyc;

namespace AZOA.WebAPI.Interfaces.Managers;

/// <summary>Operator-only read of the KYC gate's verdict and deciding factor; see <c>Services/Kyc/AGENTS.md</c> §gate-diagnosis.</summary>
public interface IKycGateDiagnostics
{
    /// <summary>The same evaluation every KYC gate entry point runs, with the deciding factor and (when held) the hold cause.</summary>
    Task<KycGateDiagnosis> DiagnoseAsync(Guid userId, Guid? tenantId, CancellationToken ct = default);
}
