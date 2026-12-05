using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Services.Fiat.Reversal;

namespace AZOA.WebAPI.Services.Kyc;

/// <summary>
/// The money routes' verdict in two layers: <see cref="KycGateService"/>'s KYC evaluation plus the reversal risk hold that
/// <see cref="RiskHoldValueGate"/> applies around it. See <c>Services/Kyc/AGENTS.md</c> §gate-diagnosis.
/// </summary>
public sealed class ValueGateDiagnostics(KycGateService kyc, IFiatReversalLedger? reversals = null) : IKycGateDiagnostics
{
    /// <inheritdoc/>
    public async Task<KycGateDiagnosis> DiagnoseAsync(Guid userId, Guid? tenantId, CancellationToken ct = default)
    {
        var verdict = await kyc.DiagnoseKycAsync(userId, tenantId, true, ct);
        // Same read and the same fail-closed rule as RiskHoldValueGate.RequireNoRiskHoldAsync (an unreadable flag holds).
        var held = reversals is not null && userId != Guid.Empty
            && await reversals.HasActiveFlagAsync(userId, ct) is var flagged && (flagged.IsError || flagged.Result);
        return verdict.WithRiskHold(held);
    }

    /// <inheritdoc/>
    public Task<KycGateDiagnosis> DiagnoseKycAsync(Guid userId, Guid? tenantId, bool includeNodeScopeHolds, CancellationToken ct = default)
        => kyc.DiagnoseKycAsync(userId, tenantId, includeNodeScopeHolds, ct);
}
