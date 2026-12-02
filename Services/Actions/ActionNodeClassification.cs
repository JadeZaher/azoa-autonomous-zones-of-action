using AZOA.WebAPI.Models.Actions;
using ActionDef = AZOA.WebAPI.Models.Actions.ActionDefinition;

namespace AZOA.WebAPI.Services.Actions;

/// <summary>How a step affects the person running it.</summary>
public enum ActionNodeEffectKind
{
    /// <summary>Reads or computes only; nothing in the runner's account changes.</summary>
    ReadOnly,

    /// <summary>Moves value or commits it (disclosed as an economic entry; the handler's chain-capability flag also applies).</summary>
    Economic,

    /// <summary>Creates, changes, deletes, moves or deploys something in the runner's account without moving value.</summary>
    AccountAffecting,
}

/// <summary>One step type's classification. <see cref="ChangesExistingById"/> means it acts on an object named by id.</summary>
public readonly record struct ActionNodeClassification(ActionNodeEffectKind Kind, string Effect = "", string Subject = "", bool ChangesExistingById = false);

/// <summary>
/// The one table that says what every step type does to the runner. The consent manifest, the "shared workflow" publish rule and the
/// exhaustiveness test all read it, so they cannot drift; a type missing from it is treated as account-affecting by id (disclosed and
/// refused for member-shared workflows). See Services/Actions/AGENTS.md §economic-manifest.
/// </summary>
public static class ActionNodeClassifications
{
    private static readonly ActionNodeClassification ReadOnly = new(ActionNodeEffectKind.ReadOnly);
    private static readonly ActionNodeClassification Economic = new(ActionNodeEffectKind.Economic);

    private static ActionNodeClassification Create(string subject) => new(ActionNodeEffectKind.AccountAffecting, "create", subject);

    private static ActionNodeClassification Change(string effect, string subject)
        => new(ActionNodeEffectKind.AccountAffecting, effect, subject, ChangesExistingById: true);

    /// <summary>Fail-closed result for a type nobody classified.</summary>
    public static readonly ActionNodeClassification Unclassified = Change("change", "item");

    private static readonly Dictionary<ActionNodeType, ActionNodeClassification> Table = new()
    {
        [ActionNodeType.HolonCreate] = Create("record"),
        [ActionNodeType.HolonClone] = Create("record"),
        [ActionNodeType.HolonUpdate] = Change("change", "record"),
        [ActionNodeType.HolonInteract] = Change("change", "record"),
        [ActionNodeType.HolonDelete] = Change("delete", "record"),
        [ActionNodeType.HolonMoveSubtree] = Change("move", "record tree"),
        [ActionNodeType.HolonPropagate] = Change("change", "record tree"),
        [ActionNodeType.HolonCompose] = Change("change", "record"),
        [ActionNodeType.HolonGet] = ReadOnly,
        [ActionNodeType.HolonQuery] = ReadOnly,
        [ActionNodeType.HolonGetChildren] = ReadOnly,
        [ActionNodeType.HolonGetPeers] = ReadOnly,
        [ActionNodeType.HolonGetAncestors] = ReadOnly,
        [ActionNodeType.HolonGetDescendants] = ReadOnly,

        [ActionNodeType.NftMint] = Economic,
        [ActionNodeType.NftTransfer] = Economic,
        [ActionNodeType.NftBurn] = Economic,
        [ActionNodeType.NftGet] = ReadOnly,
        [ActionNodeType.NftQuery] = ReadOnly,
        [ActionNodeType.NftGetMetadata] = ReadOnly,

        [ActionNodeType.WalletCreate] = Create("wallet entry"),
        [ActionNodeType.WalletUpdate] = Change("change", "wallet entry"),
        [ActionNodeType.WalletDelete] = Change("delete", "wallet entry"),
        [ActionNodeType.WalletSetDefault] = Change("change", "default wallet"),
        [ActionNodeType.WalletGet] = ReadOnly,
        [ActionNodeType.WalletQuery] = ReadOnly,
        [ActionNodeType.WalletGetPortfolio] = ReadOnly,

        [ActionNodeType.ActionGraphBundleGenerate] = Create("bundle"),
        [ActionNodeType.ActionGraphBundleDeploy] = Change("deploy", "bundle"),

        [ActionNodeType.Search] = ReadOnly,
        [ActionNodeType.UserNFTGetComposite] = ReadOnly,
        [ActionNodeType.BlockchainExecute] = Economic,

        [ActionNodeType.Condition] = ReadOnly,
        [ActionNodeType.ComposeOutputs] = ReadOnly,
        [ActionNodeType.GateCheck] = ReadOnly,
        [ActionNodeType.Emit] = ReadOnly,

        [ActionNodeType.Swap] = Economic,
        [ActionNodeType.Grant] = Economic,
        [ActionNodeType.Transfer] = Economic,
        [ActionNodeType.Refund] = Economic,
        [ActionNodeType.FungibleTokenCreate] = Economic,
        [ActionNodeType.Bridge] = Economic,
        [ActionNodeType.Back] = Economic,
        [ActionNodeType.CredentialRevoke] = Economic,

        [ActionNodeType.GovernanceProposalCreate] = Create("proposal"),
        [ActionNodeType.GovernanceVote] = Create("vote"),
        [ActionNodeType.GovernanceTally] = Change("change", "tally"),

        [ActionNodeType.LoanOpen] = Create("loan ledger"),
        [ActionNodeType.LoanRepaymentRecord] = Change("change", "loan ledger"),
        [ActionNodeType.LoanBalance] = ReadOnly,

        // Hold rails commit or move units in the platform-custodial account: economic, so disclosed as value-moving entries.
        [ActionNodeType.Hold] = Economic,
        [ActionNodeType.Release] = Economic,
        [ActionNodeType.HoldRefund] = Economic,
        [ActionNodeType.ReleaseIntoHold] = Economic,
    };

    /// <summary>True when the type is explicitly classified; the exhaustiveness test requires this for every enum value.</summary>
    public static bool IsClassified(ActionNodeType type) => Table.ContainsKey(type);

    /// <summary>The classification of a step type; an unclassified type is account-affecting by id.</summary>
    public static ActionNodeClassification For(ActionNodeType type) => Table.TryGetValue(type, out var found) ? found : Unclassified;

    /// <summary>
    /// The first step that changes an existing object by id (see <see cref="ActionNodeClassification.ChangesExistingById"/>), or null.
    /// A shared workflow by a non-developer may not contain one: a step name or a path into another step's output cannot prove the id
    /// was created by this run (names can repeat or collide, outputs can carry pre-existing ids), so there is no binding exception.
    /// </summary>
    public static ActionNode? FindStepChangingExistingObject(ActionDef action)
        => action.Nodes.OrderBy(node => node.ExecutionOrder)
            .FirstOrDefault(node => For(node.NodeType) is { Kind: ActionNodeEffectKind.AccountAffecting, Effect: not "create" });
}
