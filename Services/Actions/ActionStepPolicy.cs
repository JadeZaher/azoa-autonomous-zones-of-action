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

/// <summary>Starting-credential kinds the step policy can gate.</summary>
[Flags]
public enum GatedCredentials { None = 0, ConnectorGrant = 1, ApiKey = 2, FirstPartySession = 4 }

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
        [ActionNodeType.BlockchainExecute] = ActionStepClass.Member, // classified Economic; fail safe until a renderer proves it is a read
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

    /// <summary>Kinds that create debt or deploy code: Device tier whatever their effect class says.</summary>
    public static readonly IReadOnlySet<ActionNodeType> DebtAndDeployKinds = new HashSet<ActionNodeType>
    {
        ActionNodeType.LoanOpen, ActionNodeType.LoanRepaymentRecord, ActionNodeType.ActionGraphBundleDeploy,
    };

    /// <summary>
    /// Publishes something irreversible in the member's name to a whole electorate (up to 100,000 members at creation,
    /// ConsumerGovernanceService.CreateAsync:51-80; a recorded tally is final, FinalizeAsync:21,33): Device tier. A cast vote is NOT here:
    /// it can be changed while voting is open (SurrealGovernanceStore.Voting.cs upserts the same person claim), so GovernanceVote stays Session.
    /// </summary>
    public static readonly IReadOnlySet<ActionNodeType> ElectionPublicationKinds = new HashSet<ActionNodeType>
    {
        ActionNodeType.GovernanceProposalCreate, ActionNodeType.GovernanceTally,
    };

    /// <summary>Governance acts on membership decisions: always a live member decision, never a standing licence.</summary>
    public static readonly IReadOnlySet<ActionNodeType> GovernanceKinds = new HashSet<ActionNodeType>
    {
        ActionNodeType.GovernanceProposalCreate, ActionNodeType.GovernanceVote, ActionNodeType.GovernanceTally,
    };

    /// <summary>True when the kind may need a signing scope for SOME config (the scope table answers non-empty or unknown).</summary>
    public static bool MaySign(ActionNodeType kind)
        => AZOA.WebAPI.Helpers.ActionSigningScopes.Required(kind, string.Empty) is not { Count: 0 };

    /// <summary>
    /// D2 from facts, not a hand list: Device for every kind that may sign, moves value (Economic), changes custody or
    /// credentials, creates debt or deploys, or is unclassified; Session otherwise.
    /// </summary>
    public static MemberApprovalTier TierOf(ActionNodeType kind)
        => CustodyKinds.Contains(kind) || DebtAndDeployKinds.Contains(kind) || ElectionPublicationKinds.Contains(kind) || MaySign(kind)
            || ActionNodeClassifications.For(kind).Kind == ActionNodeEffectKind.Economic || !ActionNodeClassifications.IsClassified(kind)
            ? MemberApprovalTier.Device : MemberApprovalTier.Session;

    /// <summary>D3 never-list: every Device-tier kind and every governance kind.</summary>
    public static bool IsNeverPreAuthorisable(ActionNodeType kind) => TierOf(kind) == MemberApprovalTier.Device || GovernanceKinds.Contains(kind);

    public static ActionStepClass Classify(ActionNodeType kind) => Classes.TryGetValue(kind, out var value) ? value : ActionStepClass.Member;

    /// <summary>
    /// D3 allow-list (security review R5): the ONLY kinds a member may pre-authorise for an assistant. A new kind is not
    /// pre-authorisable until it is added here, and the derived rules below still have to agree.
    /// </summary>
    public static readonly IReadOnlySet<ActionNodeType> PreAuthorisableKinds = new HashSet<ActionNodeType>
    {
        ActionNodeType.HolonUpdate, ActionNodeType.HolonDelete, ActionNodeType.HolonInteract, ActionNodeType.HolonPropagate,
        ActionNodeType.HolonCompose, ActionNodeType.HolonClone, ActionNodeType.HolonMoveSubtree, ActionNodeType.ActionGraphBundleGenerate,
    };

    /// <summary>True when a member may pre-authorise an assistant for this kind: allow-listed AND a session-tier member kind.</summary>
    public static bool CanPreAuthorise(ActionNodeType kind)
        => PreAuthorisableKinds.Contains(kind) && Classify(kind) == ActionStepClass.Member && !IsNeverPreAuthorisable(kind);

    /// <summary>The connector grant a run was started under (witness <c>McpGrantId</c>), or null.</summary>
    public static string? DelegatedGrantOf(ActionRun run) => WitnessOf(run)?.McpGrantId;

    /// <summary>
    /// THE credential seam (Services/Actions/Approvals/AGENTS.md §credential-rule): which starting credentials the step policy gates.
    /// Today only <see cref="GatedCredentials.ConnectorGrant"/>; adding API keys / DevKit keys is an owner decision and a one-line
    /// change to <see cref="Gated"/>.
    /// </summary>
    public static bool AppliesTo(ActionRun run) => (Gated & CredentialOf(run)) != GatedCredentials.None;

    /// <summary>The credential kinds gated today.</summary>
    public static readonly GatedCredentials Gated = GatedCredentials.ConnectorGrant;

    /// <summary>Which kind of credential started <paramref name="run"/>.</summary>
    public static GatedCredentials CredentialOf(ActionRun run) => WitnessOf(run) switch
    {
        null => GatedCredentials.None,
        { McpGrantId: not null } => GatedCredentials.ConnectorGrant,
        { ApiKeyId: not null } => GatedCredentials.ApiKey,
        _ => GatedCredentials.FirstPartySession,
    };

    private static SigningCredentialWitness? WitnessOf(ActionRun run)
        => run.AuthenticationWitnessJson is null ? null : JsonSerializer.Deserialize<SigningCredentialWitness>(run.AuthenticationWitnessJson);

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
