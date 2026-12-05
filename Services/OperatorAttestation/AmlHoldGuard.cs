using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Services.Kyc;

namespace AZOA.WebAPI.Services.OperatorAttestation;

/// <summary>Why an AML hold applies; operator-only (never shown to the subject or a tenant).</summary>
public static class AmlHoldCauses
{
    public const string UnresolvedHit = "unresolved-hit";
    public const string LineageNotCleared = "lineage-not-cleared";
    public const string LedgerUnreadable = "ledger-unreadable";
    public const string RowLimitReached = "row-limit-reached";
}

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
        => await HoldCauseAsync(screening, userId, tenantId, ct) is not null;

    /// <summary>The <see cref="AmlHoldCauses"/> value of the first hold found, or null when every lineage is clear.</summary>
    public static async Task<string?> HoldCauseAsync(IKycScreeningStore? screening, Guid userId, Guid? tenantId, CancellationToken ct,
        bool includeNodeScope = true)
    {
        if (screening is null)
            return AmlHoldCauses.LedgerUnreadable;
        var scopes = tenantId is { } tenant && tenant != Guid.Empty
            ? includeNodeScope ? new Guid?[] { tenant, null } : [tenant]
            : new Guid?[] { null };
        foreach (var scope in scopes)
        {
            var rows = await screening.GetResultsForUserAsync(userId, scope, ReadLimit, ct);
            if (rows.IsError || rows.Result is null)
                return AmlHoldCauses.LedgerUnreadable;
            if (rows.Result.Count >= ReadLimit)
                return AmlHoldCauses.RowLimitReached;
            foreach (var lineage in rows.Result.GroupBy(row => row.LineageKey ?? string.Empty))
                switch (KycAmlStreams.Effective(lineage.ToList()))
                {
                    case KycScreeningDecision.NO_HIT: break;
                    case KycScreeningDecision.HIT: return AmlHoldCauses.UnresolvedHit;
                    default: return AmlHoldCauses.LineageNotCleared;
                }
        }
        return null;
    }
}
