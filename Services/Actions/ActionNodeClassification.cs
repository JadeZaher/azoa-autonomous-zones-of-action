using System.Text.Json;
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
    /// The first step that changes an existing object by id where the target is not provably an object an earlier step of the same
    /// run created: a literal GUID anywhere in its config, or a <c>$from</c> that is not <c>upstream.X</c>/<c>run.X</c> of a step
    /// whose effect is "create" (so never a literal id, a runner input, or a read of something that already exists).
    /// Null when every such step is bound to run-created objects.
    /// </summary>
    public static (ActionNode Node, string Reason)? FindUnboundTarget(ActionDef action)
    {
        var creators = action.Nodes.Where(node => For(node.NodeType) is { Kind: ActionNodeEffectKind.AccountAffecting, Effect: "create" })
            .Select(node => node.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var node in action.Nodes.OrderBy(item => item.ExecutionOrder))
        {
            if (!For(node.NodeType).ChangesExistingById) continue;
            var reason = UnboundReason(node.Config, creators);
            if (reason is not null) return (node, reason);
        }
        return null;
    }

    private static string? UnboundReason(string? config, HashSet<string> creators)
    {
        if (string.IsNullOrWhiteSpace(config)) return null;
        try
        {
            using var document = JsonDocument.Parse(config);
            return Walk(document.RootElement, creators);
        }
        catch (JsonException)
        {
            return "its settings could not be read";
        }
    }

    private static string? Walk(JsonElement element, HashSet<string> creators)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String when Guid.TryParse(element.GetString(), out _):
                return "it names a specific existing id";
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("$from"))
                    {
                        var path = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : "";
                        var parts = path.Split('.');
                        var scoped = parts.Length >= 2 && parts[0] is "upstream" or "run";
                        if (!(parts.Length >= 2 && (parts[0] is "upstream" or "run") && creators.Contains(parts[1])))
                            return scoped ? "its target comes from a step that does not create it" : "its target comes from outside this run";
                        continue;
                    }
                    if (Walk(property.Value, creators) is { } nested) return nested;
                }
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (Walk(item, creators) is { } nested) return nested;
                return null;
            default:
                return null;
        }
    }
}
