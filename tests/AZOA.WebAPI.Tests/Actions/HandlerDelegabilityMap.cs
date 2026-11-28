using AZOA.WebAPI.Services.Actions.Handlers;

namespace AZOA.WebAPI.Tests.Actions;

/// <summary>How far a workflow node handler may be delegated to an agent.</summary>
public enum HandlerDelegability
{
    /// <summary>Pure read, compose, condition, search or emit; no value or authority effect.</summary>
    NoValue,

    /// <summary>May run delegated only under a value cap (no handler qualifies yet).</summary>
    ValueCapped,

    /// <summary>Touches value, authority, governance, holons or wallets; never delegable.</summary>
    NeverDelegable,
}

/// <summary>Classification of every workflow node handler; see AGENTS.md in this directory.</summary>
public static class HandlerDelegabilityMap
{
    /// <summary>Handlers that must stay never-delegable regardless of future edits to the map.</summary>
    public static readonly IReadOnlyList<Type> MustBeNeverDelegable =
    [
        typeof(TransferNodeHandler),
        typeof(SwapNodeHandler),
        typeof(HoldNodeHandler),
        typeof(ReleaseNodeHandler),
        typeof(RefundNodeHandler),
        typeof(BridgeNodeHandler),
        typeof(BlockchainExecuteNodeHandler),
        typeof(NftTransferNodeHandler),
        typeof(NftMintNodeHandler),
        typeof(NftBurnNodeHandler),
        typeof(LoanOpenNodeHandler),
        typeof(GrantNodeHandler),
        typeof(FungibleTokenCreateNodeHandler),
        typeof(WalletDeleteNodeHandler),
        typeof(CredentialRevokeNodeHandler),
        typeof(ActionGraphBundleDeployNodeHandler),
    ];

    /// <summary>Every concrete handler type mapped to its classification.</summary>
    public static readonly IReadOnlyDictionary<Type, HandlerDelegability> Classification = Build();

    private static Dictionary<Type, HandlerDelegability> Build()
    {
        var map = new Dictionary<Type, HandlerDelegability>();

        foreach (var type in new[]
        {
            typeof(ComposeOutputsNodeHandler),
            typeof(ConditionNodeHandler),
            typeof(EmitNodeHandler),
            typeof(GateCheckNodeHandler),
            typeof(SearchNodeHandler),
            typeof(HolonGetNodeHandler),
            typeof(HolonGetAncestorsNodeHandler),
            typeof(HolonGetChildrenNodeHandler),
            typeof(HolonGetDescendantsNodeHandler),
            typeof(HolonGetPeersNodeHandler),
            typeof(HolonQueryNodeHandler),
            typeof(NftGetNodeHandler),
            typeof(NftGetMetadataNodeHandler),
            typeof(NftQueryNodeHandler),
            typeof(UserNFTGetCompositeNodeHandler),
            typeof(WalletGetNodeHandler),
            typeof(WalletGetPortfolioNodeHandler),
            typeof(WalletQueryNodeHandler),
            typeof(LoanBalanceNodeHandler),
        })
            map[type] = HandlerDelegability.NoValue;

        foreach (var type in new[]
        {
            // value movement and settlement
            typeof(TransferNodeHandler),
            typeof(SwapNodeHandler),
            typeof(HoldNodeHandler),
            typeof(HoldRefundNodeHandler),
            typeof(ReleaseNodeHandler),
            typeof(ReleaseIntoHoldNodeHandler),
            typeof(RefundNodeHandler),
            typeof(BridgeNodeHandler),
            typeof(BackNodeHandler),
            typeof(BlockchainExecuteNodeHandler),
            typeof(GrantNodeHandler),
            typeof(FungibleTokenCreateNodeHandler),
            // NFT mutation
            typeof(NftTransferNodeHandler),
            typeof(NftMintNodeHandler),
            typeof(NftBurnNodeHandler),
            // loan ledger mutation
            typeof(LoanOpenNodeHandler),
            typeof(LoanRepaymentRecordNodeHandler),
            // wallet mutation
            typeof(WalletCreateNodeHandler),
            typeof(WalletDeleteNodeHandler),
            typeof(WalletSetDefaultNodeHandler),
            typeof(WalletUpdateNodeHandler),
            // authority and governance
            typeof(CredentialRevokeNodeHandler),
            typeof(GovernanceProposalCreateNodeHandler),
            typeof(GovernanceVoteNodeHandler),
            typeof(GovernanceTallyNodeHandler),
            typeof(ActionGraphBundleGenerateNodeHandler),
            typeof(ActionGraphBundleDeployNodeHandler),
            // holon mutation
            typeof(HolonCloneNodeHandler),
            typeof(HolonComposeNodeHandler),
            typeof(HolonCreateNodeHandler),
            typeof(HolonDeleteNodeHandler),
            typeof(HolonInteractNodeHandler),
            typeof(HolonMoveSubtreeNodeHandler),
            typeof(HolonPropagateNodeHandler),
            typeof(HolonUpdateNodeHandler),
        })
            map[type] = HandlerDelegability.NeverDelegable;

        return map;
    }
}
