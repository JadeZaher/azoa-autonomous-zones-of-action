using System.Text.Json;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Signing;

namespace AZOA.WebAPI.Services.Actions;

/// <summary>Who may complete a step of a run started by a delegated credential.</summary>
public enum ActionStepClass
{
    /// <summary>The run executes it without the member (the credential ceiling and signing fence still apply).</summary>
    Auto,

    /// <summary>The run parks (<see cref="ActionStepPolicy.MemberActionRequired"/>) until the member approves it on the node.</summary>
    Member,
}

/// <summary>How the member proves an approval (owner decision D2).</summary>
public enum MemberApprovalTier
{
    /// <summary>The member's own first-party login, signed in recently.</summary>
    Session,

    /// <summary>A request signed by the member's enrolled AZOA Authenticator device, on top of the session.</summary>
    Device,
}

/// <summary>
/// The engine's one step-kind policy for runs started by a delegated credential (spec §D, owner decisions D2-D4).
/// See Services/Actions/Approvals/AGENTS.md §step-policy.
/// </summary>
public static class ActionStepPolicy
{
    /// <summary>Reason code a parked member step carries.</summary>
    public const string MemberActionRequired = "MEMBER_ACTION_REQUIRED";

    /// <summary>Execution recovery state of a parked member step.</summary>
    public const string NeedsMemberAction = "NeedsMemberAction";

    /// <summary>Every step kind, classified. A kind missing here is <see cref="ActionStepClass.Member"/> and fails the coverage test.</summary>
    public static readonly IReadOnlyDictionary<ActionNodeType, ActionStepClass> Classes = new Dictionary<ActionNodeType, ActionStepClass>
    {
        // Control flow, outputs and reads.
        [ActionNodeType.Condition] = ActionStepClass.Auto,
        [ActionNodeType.GateCheck] = ActionStepClass.Auto,
        [ActionNodeType.ComposeOutputs] = ActionStepClass.Auto,
        [ActionNodeType.Emit] = ActionStepClass.Auto, // D4; delivers only to the acting tenant's registration
        [ActionNodeType.HolonGet] = ActionStepClass.Auto,
        [ActionNodeType.HolonQuery] = ActionStepClass.Auto,
        [ActionNodeType.HolonGetChildren] = ActionStepClass.Auto,
        [ActionNodeType.HolonGetPeers] = ActionStepClass.Auto,
        [ActionNodeType.HolonGetAncestors] = ActionStepClass.Auto,
        [ActionNodeType.HolonGetDescendants] = ActionStepClass.Auto,
        [ActionNodeType.NftGet] = ActionStepClass.Auto,
        [ActionNodeType.NftQuery] = ActionStepClass.Auto,
        [ActionNodeType.NftGetMetadata] = ActionStepClass.Auto,
        [ActionNodeType.WalletGet] = ActionStepClass.Auto,
        [ActionNodeType.WalletQuery] = ActionStepClass.Auto,
        [ActionNodeType.WalletGetPortfolio] = ActionStepClass.Auto,
        [ActionNodeType.Search] = ActionStepClass.Auto,
        [ActionNodeType.UserNFTGetComposite] = ActionStepClass.Auto,
        [ActionNodeType.BlockchainExecute] = ActionStepClass.Auto, // an owner-scoped read of the member's own operation
        [ActionNodeType.LoanBalance] = ActionStepClass.Auto,
        [ActionNodeType.HolonCreate] = ActionStepClass.Auto, // ordinary records only (ReservedRecordRefusal)

        // Profile, data, loans, governance, custody and credentials.
        [ActionNodeType.HolonUpdate] = ActionStepClass.Member,
        [ActionNodeType.HolonDelete] = ActionStepClass.Member,
        [ActionNodeType.HolonInteract] = ActionStepClass.Member,
        [ActionNodeType.HolonPropagate] = ActionStepClass.Member,
        [ActionNodeType.HolonCompose] = ActionStepClass.Member,
        [ActionNodeType.HolonClone] = ActionStepClass.Member,
        [ActionNodeType.HolonMoveSubtree] = ActionStepClass.Member,
        [ActionNodeType.WalletCreate] = ActionStepClass.Member,
        [ActionNodeType.WalletUpdate] = ActionStepClass.Member,
        [ActionNodeType.WalletDelete] = ActionStepClass.Member,
        [ActionNodeType.WalletSetDefault] = ActionStepClass.Member,
        [ActionNodeType.LoanOpen] = ActionStepClass.Member,
        [ActionNodeType.LoanRepaymentRecord] = ActionStepClass.Member,
        [ActionNodeType.GovernanceProposalCreate] = ActionStepClass.Member,
        [ActionNodeType.GovernanceVote] = ActionStepClass.Member,
        [ActionNodeType.GovernanceTally] = ActionStepClass.Member,
        [ActionNodeType.ActionGraphBundleGenerate] = ActionStepClass.Member,
        [ActionNodeType.ActionGraphBundleDeploy] = ActionStepClass.Member,
        // Signing steps.
        [ActionNodeType.NftMint] = ActionStepClass.Member,
        [ActionNodeType.NftTransfer] = ActionStepClass.Member,
        [ActionNodeType.NftBurn] = ActionStepClass.Member,
        [ActionNodeType.Swap] = ActionStepClass.Member,
        [ActionNodeType.Grant] = ActionStepClass.Member,
        [ActionNodeType.Transfer] = ActionStepClass.Member,
        [ActionNodeType.Refund] = ActionStepClass.Member,
        [ActionNodeType.FungibleTokenCreate] = ActionStepClass.Member,
        [ActionNodeType.Bridge] = ActionStepClass.Member,
        [ActionNodeType.Back] = ActionStepClass.Member,
        [ActionNodeType.CredentialRevoke] = ActionStepClass.Member,
        [ActionNodeType.Hold] = ActionStepClass.Member,
        [ActionNodeType.Release] = ActionStepClass.Member,
        [ActionNodeType.HoldRefund] = ActionStepClass.Member,
        [ActionNodeType.ReleaseIntoHold] = ActionStepClass.Member,
    };

    /// <summary>Custody and credential kinds: always a device approval and never pre-authorisable (spec §D never-list).</summary>
    public static readonly IReadOnlySet<ActionNodeType> CustodyKinds = new HashSet<ActionNodeType>
    {
        ActionNodeType.WalletCreate, ActionNodeType.WalletUpdate, ActionNodeType.WalletDelete, ActionNodeType.WalletSetDefault,
        ActionNodeType.CredentialRevoke,
    };

    /// <summary>
    /// Kinds an assistant may never be pre-authorised for (D3): custody/credential kinds plus every Economic kind (Phase 1 cap is
    /// zero). Key export/rotation, membership/role/consent, device and workflow-access changes are not step kinds; a new kind in
    /// those categories must be added here when it is created.
    /// </summary>
    public static bool IsNeverPreAuthorisable(ActionNodeType kind)
        => CustodyKinds.Contains(kind) || ActionNodeClassifications.For(kind).Kind == ActionNodeEffectKind.Economic
           || !ActionNodeClassifications.IsClassified(kind);

    public static ActionStepClass Classify(ActionNodeType kind) => Classes.TryGetValue(kind, out var value) ? value : ActionStepClass.Member;

    /// <summary>D2: Economic and custody kinds need the authenticator device; the rest a recent-login session.</summary>
    public static MemberApprovalTier TierOf(ActionNodeType kind)
        => CustodyKinds.Contains(kind) || ActionNodeClassifications.For(kind).Kind == ActionNodeEffectKind.Economic
            || !ActionNodeClassifications.IsClassified(kind)
            ? MemberApprovalTier.Device : MemberApprovalTier.Session;

    /// <summary>True when a member may pre-authorise an assistant for this kind (a non-custody, non-Economic member step).</summary>
    public static bool CanPreAuthorise(ActionNodeType kind) => Classify(kind) == ActionStepClass.Member && !IsNeverPreAuthorisable(kind);

    /// <summary>
    /// The credential rule: a run is subject to this policy when the credential that started it is delegated to an assistant
    /// (an <c>mcp_access</c> connector grant). The member's own first-party session, API keys and DevKit keys are not
    /// (Services/Actions/Approvals/AGENTS.md §credential-rule).
    /// </summary>
    public static string? DelegatedGrantOf(ActionRun run)
        => run.AuthenticationWitnessJson is null ? null : JsonSerializer.Deserialize<SigningCredentialWitness>(run.AuthenticationWitnessJson)?.McpGrantId;

    /// <summary>True when <paramref name="run"/> is subject to the step policy.</summary>
    public static bool AppliesTo(ActionRun run) => DelegatedGrantOf(run) is not null;

    /// <summary>
    /// Auto kinds that could forge what a Member kind owns: a delegated run may create only ordinary records. Any non-empty holon
    /// asset type, or a config the handler would parse differently (repeated keys), is refused.
    /// </summary>
    public static string? ReservedRecordRefusal(ActionNodeType kind, string? resolvedConfig)
    {
        if (kind != ActionNodeType.HolonCreate) return null;
        if (ActionNodeConfigRegistry.HasDuplicateKeys(resolvedConfig)
            || !ActionNodeConfig.TryDeserialize<AZOA.WebAPI.Models.HolonCreateModel>(resolvedConfig, nameof(ActionNodeType.HolonCreate), out var model, out _))
            return "This record cannot be read the way the step would create it.";
        return string.IsNullOrWhiteSpace(model.AssetType) ? null
            : $"A run started through the MCP connector cannot create a record of system type \"{model.AssetType}\"; only ordinary records.";
    }
}
