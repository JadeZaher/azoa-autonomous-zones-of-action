using AZOA.WebAPI.Models.Actions;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>Why a member step kind cannot be approved on the approval page, and where the member can do the thing themselves.</summary>
public sealed record CannotApproveHere(string Does, string Why, string? Link = null, string? LinkLabel = null);

/// <summary>
/// The honest page for member kinds the node cannot describe faithfully: what the step is, why it is not approvable here and, where a
/// first-party page exists, a link to it. Every text is fixed here, never taken from the workflow. A member kind is either rendered
/// by <see cref="MemberStepRenderer"/> or listed here (<c>Every_member_step_kind_is_rendered_or_explicitly_not_approvable_here</c>).
/// See Services/Actions/Approvals/AGENTS.md §renderer.
/// </summary>
public static class MemberStepExplanations
{
    private const string StopAndDoIt = "This run cannot continue after you do it yourself: stop it here, then do it on the page below.";

    private static readonly IReadOnlyDictionary<ActionNodeType, CannotApproveHere> Table = new Dictionary<ActionNodeType, CannotApproveHere>
    {
        [ActionNodeType.WalletCreate] = new("Add a wallet at an address the workflow names",
            "AZOA would only record that address; nothing here shows it is yours, so approving could put someone else's address in your wallet list. Create or link your own wallet instead.",
            "/wallets", "Wallets"),
        [ActionNodeType.Refund] = new("Send back an NFT moved by an earlier step",
            "It acts on the earlier transfer as it stands when the step runs, not on its own inputs, so this page cannot state what will move."),
        [ActionNodeType.Swap] = new("Swap one asset for another",
            "What you receive and what it costs come from a live price quote taken when the step runs, so this page cannot state them in advance.",
            "/swap", "Swap"),
        [ActionNodeType.FungibleTokenCreate] = new("Create a new fungible token",
            "Creating a token sets its supply on a chain and spends network fees. This page cannot yet state the issuing account and the fee from the node's own records."),
        [ActionNodeType.Bridge] = new("Move an asset from one chain to another",
            "The step does not name which of your wallets pays, and the route and fees are fixed when it runs, so this page cannot state them in advance.",
            "/bridge", "Bridge"),
        [ActionNodeType.Back] = new("Reverse an earlier bridge transfer",
            "It acts on the earlier bridge transaction as it stands when the step runs, so this page cannot state what will move.",
            "/bridge", "Bridge"),
        [ActionNodeType.CredentialRevoke] = new("Take back a credential you issued",
            "It is an irreversible clawback on the chain. This page cannot yet show the credential's holder and the cost from the node's own records."),
        [ActionNodeType.Hold] = new("Place funds on hold",
            "Hold steps run only against a custody mandate you set up separately; there is no input on the step that this page can show faithfully.",
            "/holds", "Holds"),
        [ActionNodeType.Release] = new("Release held funds",
            "Hold steps run only against a custody mandate you set up separately; there is no input on the step that this page can show faithfully.",
            "/holds", "Holds"),
        [ActionNodeType.HoldRefund] = new("Refund held funds",
            "Hold steps run only against a custody mandate you set up separately; there is no input on the step that this page can show faithfully.",
            "/holds", "Holds"),
        [ActionNodeType.ReleaseIntoHold] = new("Release held funds into a new hold",
            "Hold steps run only against a custody mandate you set up separately; there is no input on the step that this page can show faithfully.",
            "/holds", "Holds"),
        [ActionNodeType.BlockchainExecute] = new("Run a blockchain call",
            "Its settings are free-form, so the node cannot say what it will do. Approving it would mean approving text the workflow's author wrote.",
            "/blockchain", "Blockchain"),
        [ActionNodeType.ActionGraphBundleGenerate] = new("Generate a deployable package from a bundle",
            "This page cannot yet describe the generation request from the bundle's own records.",
            "/action-graph-bundle", "Action graph bundles"),
        [ActionNodeType.ActionGraphBundleDeploy] = new("Deploy a bundle",
            "A deployment can run code or a contract, and this page cannot yet summarise it from typed fields.",
            "/action-graph-bundle", "Action graph bundles"),
    };

    public static IReadOnlySet<ActionNodeType> Kinds { get; } = new HashSet<ActionNodeType>(Table.Keys);

    public static CannotApproveHere? Reason(ActionNodeType kind) => Table.GetValueOrDefault(kind);

    /// <summary>The not-approvable page for <paramref name="kind"/>, or null when the kind is not in the table.</summary>
    public static RenderedStep? For(ActionNodeType kind)
    {
        if (!Table.TryGetValue(kind, out var reason)) return null;
        List<StepFact> facts = [new("What this step does", reason.Does), new("Why it cannot be approved here", reason.Why)];
        facts.Add(new("What you can do", reason.Link is null ? "Stop this run here. This step cannot be done from AZOA's approval page." : $"{StopAndDoIt} ({reason.LinkLabel})"));
        return new RenderedStep($"{reason.Does}: this step cannot be approved here", facts, false, reason.Link);
    }
}
