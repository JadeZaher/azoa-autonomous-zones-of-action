using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Services.Kyc;

namespace AZOA.WebAPI.Services.OperatorAttestation;

/// <summary>
/// An operator attestation never masks an AML/sanctions hold. A hold is any screening lineage of the subject
/// (in the tenant scope and the node scope) whose effective verdict is not NO_HIT; unreadable or truncated
/// history is a hold. See <c>Services/OperatorAttestation/AGENTS.md</c> §aml.
/// </summary>
public static class AmlHoldGuard
{
    private const int ReadLimit = 500;

    /// <summary>True when the subject has an open or unreadable AML review in any scope the attestation could apply to.</summary>
    public static async Task<bool> HasHoldAsync(IKycScreeningStore? screening, Guid userId, Guid? tenantId, CancellationToken ct)
    {
        if (screening is null)
            return true;
        var scopes = tenantId is { } tenant && tenant != Guid.Empty ? new Guid?[] { tenant, null } : [null];
        foreach (var scope in scopes)
        {
            var rows = await screening.GetResultsForUserAsync(userId, scope, ReadLimit, ct);
            if (rows.IsError || rows.Result is null || rows.Result.Count >= ReadLimit)
                return true;
            foreach (var lineage in rows.Result.GroupBy(row => row.LineageKey ?? string.Empty))
                if (KycAmlStreams.Effective(lineage.ToList()) != KycScreeningDecision.NO_HIT)
                    return true;
        }
        return false;
    }
}
