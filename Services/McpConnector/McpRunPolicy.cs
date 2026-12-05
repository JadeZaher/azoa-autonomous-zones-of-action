using AZOA.WebAPI.Models.Actions;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>Who may complete a step of a run an assistant started through the connector.</summary>
public enum McpStepClass
{
    /// <summary>The assistant-started run executes it.</summary>
    Auto,

    /// <summary>The run parks (<see cref="McpRunPolicy.MemberActionRequired"/>) until the member completes it on the node.</summary>
    Member,
}

/// <summary>The one classification of step kinds for connector-started runs; see Services/McpConnector/AGENTS.md §run-policy.</summary>
public static class McpRunPolicy
{
    /// <summary>Reason code a parked member step carries.</summary>
    public const string MemberActionRequired = "MEMBER_ACTION_REQUIRED";

    /// <summary>Execution recovery state of a parked member step.</summary>
    public const string NeedsMemberAction = "NeedsMemberAction";

    /// <summary>Every step kind, classified. A kind missing here is <see cref="McpStepClass.Member"/> (fail safe) and fails the coverage test.</summary>
    public static readonly IReadOnlyDictionary<ActionNodeType, McpStepClass> Classes = new Dictionary<ActionNodeType, McpStepClass>
    {
        // Control flow, outputs and reads: auto.
        [ActionNodeType.Condition] = McpStepClass.Auto,
        [ActionNodeType.GateCheck] = McpStepClass.Auto,
        [ActionNodeType.ComposeOutputs] = McpStepClass.Auto,
        [ActionNodeType.Emit] = McpStepClass.Auto, // delivers only to the acting tenant's registration (SurrealActionEmitStore); connector runs have no tenant, so it sends nothing out
        [ActionNodeType.HolonGet] = McpStepClass.Auto,
        [ActionNodeType.HolonQuery] = McpStepClass.Auto,
        [ActionNodeType.HolonGetChildren] = McpStepClass.Auto,
        [ActionNodeType.HolonGetPeers] = McpStepClass.Auto,
        [ActionNodeType.HolonGetAncestors] = McpStepClass.Auto,
        [ActionNodeType.HolonGetDescendants] = McpStepClass.Auto,
        [ActionNodeType.NftGet] = McpStepClass.Auto,
        [ActionNodeType.NftQuery] = McpStepClass.Auto,
        [ActionNodeType.NftGetMetadata] = McpStepClass.Auto,
        [ActionNodeType.WalletGet] = McpStepClass.Auto,
        [ActionNodeType.WalletQuery] = McpStepClass.Auto,
        [ActionNodeType.WalletGetPortfolio] = McpStepClass.Auto,
        [ActionNodeType.Search] = McpStepClass.Auto,
        [ActionNodeType.UserNFTGetComposite] = McpStepClass.Auto,
        [ActionNodeType.BlockchainExecute] = McpStepClass.Auto, // reads the member's own operation (owner-scoped lookup)
        [ActionNodeType.LoanBalance] = McpStepClass.Auto,
        [ActionNodeType.HolonCreate] = McpStepClass.Auto, // a new record in the member's account (receipts, notes)

        // Profile, data, loans, governance, custody and credentials: the member completes them.
        [ActionNodeType.HolonUpdate] = McpStepClass.Member,
        [ActionNodeType.HolonDelete] = McpStepClass.Member,
        [ActionNodeType.HolonInteract] = McpStepClass.Member,
        [ActionNodeType.HolonPropagate] = McpStepClass.Member,
        [ActionNodeType.HolonCompose] = McpStepClass.Member,
        [ActionNodeType.HolonClone] = McpStepClass.Member,
        [ActionNodeType.HolonMoveSubtree] = McpStepClass.Member,
        [ActionNodeType.WalletCreate] = McpStepClass.Member,
        [ActionNodeType.WalletUpdate] = McpStepClass.Member,
        [ActionNodeType.WalletDelete] = McpStepClass.Member,
        [ActionNodeType.WalletSetDefault] = McpStepClass.Member,
        [ActionNodeType.LoanOpen] = McpStepClass.Member,
        [ActionNodeType.LoanRepaymentRecord] = McpStepClass.Member,
        [ActionNodeType.GovernanceProposalCreate] = McpStepClass.Member,
        [ActionNodeType.GovernanceVote] = McpStepClass.Member,
        [ActionNodeType.GovernanceTally] = McpStepClass.Member,
        [ActionNodeType.ActionGraphBundleGenerate] = McpStepClass.Member,
        [ActionNodeType.ActionGraphBundleDeploy] = McpStepClass.Member,
        // Signing steps (a connector token never holds their scopes).
        [ActionNodeType.NftMint] = McpStepClass.Member,
        [ActionNodeType.NftTransfer] = McpStepClass.Member,
        [ActionNodeType.NftBurn] = McpStepClass.Member,
        [ActionNodeType.Swap] = McpStepClass.Member,
        [ActionNodeType.Grant] = McpStepClass.Member,
        [ActionNodeType.Transfer] = McpStepClass.Member,
        [ActionNodeType.Refund] = McpStepClass.Member,
        [ActionNodeType.FungibleTokenCreate] = McpStepClass.Member,
        [ActionNodeType.Bridge] = McpStepClass.Member,
        [ActionNodeType.Back] = McpStepClass.Member,
        [ActionNodeType.CredentialRevoke] = McpStepClass.Member,
        [ActionNodeType.Hold] = McpStepClass.Member,
        [ActionNodeType.Release] = McpStepClass.Member,
        [ActionNodeType.HoldRefund] = McpStepClass.Member,
        [ActionNodeType.ReleaseIntoHold] = McpStepClass.Member,
    };

    public static McpStepClass Classify(ActionNodeType type) => Classes.TryGetValue(type, out var value) ? value : McpStepClass.Member;

    /// <summary>
    /// Auto kinds that could forge what a Member kind owns: a connector-started run may create only ordinary records. Any non-empty
    /// holon asset type (loan trackers and ledger entries written by LoanOpen/LoanRepaymentRecord, governance proposals, credentials,
    /// and every system type known or not) is refused, as is a config the handler would parse differently (repeated keys).
    /// </summary>
    public static string? ConnectorStepRefusal(ActionNodeType kind, string? resolvedConfig)
    {
        if (kind != ActionNodeType.HolonCreate) return null;
        if (AZOA.WebAPI.Services.Actions.ActionNodeConfigRegistry.HasDuplicateKeys(resolvedConfig)
            || !AZOA.WebAPI.Services.Actions.ActionNodeConfig.TryDeserialize<AZOA.WebAPI.Models.HolonCreateModel>(resolvedConfig, nameof(ActionNodeType.HolonCreate), out var model, out _))
            return "This record cannot be read the way the step would create it.";
        return string.IsNullOrWhiteSpace(model.AssetType) ? null
            : $"A run started through the MCP connector cannot create a record of system type \"{model.AssetType}\"; only ordinary records.";
    }
}
