using AZOA.WebAPI.Models.Actions;

namespace AZOA.WebAPI.Services.Actions;

/// <summary>Explicit activation gates; see Services/Governance/AGENTS.md §governance-gate and round2-governance-source-review.md.</summary>
public static class NotEnabledActionNodeTypes
{
    // Governance lifted under SOURCE_VERDICT: ACCEPTED (round2-governance-source-review.md) and RUNTIME_VERDICT: ACCEPTED (round4-governance-runtime-verdict.md).
    // CredentialRevoke lifted after Phase 4 adversarial & security verification (conductor/tracks/credential-third-party-issuance_20260906/plan.md).
    private static readonly HashSet<ActionNodeType> Blocked = [];

    public static bool IsBlocked(ActionNodeType nodeType) => Blocked.Contains(nodeType);
    public static IReadOnlySet<ActionNodeType> All => Blocked;
    public static string RefusalMessage(ActionNodeType nodeType) =>
        $"Node type '{nodeType}' awaits its required authority and durable recovery review. See conductor/tracks.md.";
}
