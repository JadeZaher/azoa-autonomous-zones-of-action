using System.Text.Json;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Actions.Handlers;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>One fact the node states about a step, generated from its typed, frozen config.</summary>
public sealed record StepFact(string Label, string Value);

/// <summary>What the member approves: a node-authored title and facts, and whether it can be approved here at all.</summary>
public sealed record RenderedStep(string Title, IReadOnlyList<StepFact> Facts, bool Approvable)
{
    public static readonly RenderedStep Undescribable =
        new("This step cannot be described, so it cannot be approved here", [], false);
}

/// <summary>
/// Describes a parked member step from the SAME typed config its handler executes: the frozen (binding-resolved) config passes a
/// duplicate-key guard and is deserialised into the kind's config type with the handler's own <see cref="ActionNodeConfig.TryDeserialize{T}"/>
/// (<see cref="ActionNodeConfig.StrictOptions"/>). Facts cover every config property (<see cref="Coverage"/>) and every reference
/// must resolve, or the step is not approvable. See Services/McpConnector/AGENTS.md §approval.
/// </summary>
public sealed class McpStepRenderer(IWalletManager wallets, IHolonManager holons, IUserStore users)
{
    /// <summary>
    /// For each config type a renderer reads: the property paths it renders, and those declared not to affect the action.
    /// <c>McpRunPolicyTests.Every_config_property_of_a_rendered_kind_is_rendered_or_declared_irrelevant</c> enumerates each type's
    /// properties against this table, so a new config field breaks the test until someone decides.
    /// </summary>
    public static readonly IReadOnlyDictionary<Type, (string[] Rendered, string[] DoesNotAffectTheAction)> Coverage =
        new Dictionary<Type, (string[], string[])>
        {
            [typeof(IdConfig)] = (["Id"], []),
            [typeof(WalletSetDefaultNodeConfig)] = (["WalletId"], []),
            [typeof(WalletCreateModel)] = (["ChainType", "Address", "PublicKey", "Label", "IsDefault"], []),
            [typeof(HolonMoveNodeConfig)] = (["HolonId", "NewParentId"], []),
            [typeof(LoanOpenNodeConfig)] = (["Principal", "CurrencyCode", "CurrencyKind", "Name", "Description", "ParentHolonId", "BorrowerUserId", "LenderUserId", "Reference"], []),
            [typeof(GovernanceVoteNodeConfig)] = (["ProposalHolonId", "Option"], []),
            // A present FeeAuthorization makes the step not approvable here (see NftTransferAsync), so it is covered.
            [typeof(TransferNodeConfig)] = (["NftId", "Request.TargetUserId", "Request.WalletId", "Request.Memo", "Request.FeeAuthorization"], []),
        };

    private delegate Task<RenderedStep> Renderer(McpStepRenderer self, Guid member, string configJson);

    private static readonly IReadOnlyDictionary<ActionNodeType, Renderer> Renderers = new Dictionary<ActionNodeType, Renderer>
    {
        [ActionNodeType.WalletDelete] = (self, member, json) => Typed<IdConfig>(ActionNodeType.WalletDelete, json, c => self.WalletAsync("Delete wallet", member, c.Id)),
        [ActionNodeType.WalletSetDefault] = (self, member, json) => Typed<WalletSetDefaultNodeConfig>(ActionNodeType.WalletSetDefault, json, c => self.WalletAsync("Make default wallet", member, c.WalletId)),
        [ActionNodeType.WalletCreate] = (_, _, json) => Typed<WalletCreateModel>(ActionNodeType.WalletCreate, json, c => Task.FromResult(new RenderedStep(
            $"Add a {c.ChainType} wallet {Short(c.Address)}",
            [new("Chain", c.ChainType), new("Address", c.Address), new("Public key", c.PublicKey ?? "none"), new("Label (as written in the workflow)", c.Label ?? "none"),
             new("Becomes your default wallet", c.IsDefault ? "yes" : "no")],
            !string.IsNullOrWhiteSpace(c.ChainType) && !string.IsNullOrWhiteSpace(c.Address)))),
        [ActionNodeType.HolonDelete] = (self, member, json) => Typed<IdConfig>(ActionNodeType.HolonDelete, json, c => self.HolonAsync("Delete", member, c.Id, null)),
        [ActionNodeType.HolonMoveSubtree] = (self, member, json) => Typed<HolonMoveNodeConfig>(ActionNodeType.HolonMoveSubtree, json, c => self.HolonAsync("Move", member, c.HolonId, c.NewParentId)),
        [ActionNodeType.LoanOpen] = (self, member, json) => Typed<LoanOpenNodeConfig>(ActionNodeType.LoanOpen, json, c => self.LoanOpenAsync(member, c)),
        [ActionNodeType.GovernanceVote] = (self, member, json) => Typed<GovernanceVoteNodeConfig>(ActionNodeType.GovernanceVote, json, c => self.VoteAsync(member, c)),
        [ActionNodeType.Transfer] = (self, member, json) => Typed<TransferNodeConfig>(ActionNodeType.Transfer, json, c => self.NftTransferAsync(member, c)),
    };

    /// <summary>
    /// Member kinds with no renderer yet: NOT approvable on the connector page (the member can stop the run). A renderer built from
    /// that kind's own handler inputs must be added first. Refund, for example, acts on the source transfer resolved from earlier
    /// executions, not on its request fields, so it must not reuse the transfer renderer.
    /// </summary>
    public static readonly IReadOnlySet<ActionNodeType> NotApprovableHere = new HashSet<ActionNodeType>
    {
        ActionNodeType.Refund, ActionNodeType.NftTransfer, ActionNodeType.WalletUpdate, ActionNodeType.LoanRepaymentRecord,
        ActionNodeType.HolonUpdate, ActionNodeType.HolonInteract, ActionNodeType.HolonPropagate, ActionNodeType.HolonCompose,
        ActionNodeType.HolonClone, ActionNodeType.GovernanceProposalCreate, ActionNodeType.GovernanceTally,
        ActionNodeType.ActionGraphBundleGenerate, ActionNodeType.ActionGraphBundleDeploy, ActionNodeType.NftMint, ActionNodeType.NftBurn,
        ActionNodeType.Swap, ActionNodeType.Grant, ActionNodeType.FungibleTokenCreate, ActionNodeType.Bridge, ActionNodeType.Back,
        ActionNodeType.CredentialRevoke, ActionNodeType.Hold, ActionNodeType.Release, ActionNodeType.HoldRefund, ActionNodeType.ReleaseIntoHold,
    };

    public static IReadOnlyCollection<ActionNodeType> DescribableKinds => Renderers.Keys.ToList();

    public async Task<RenderedStep> RenderAsync(Guid member, ActionNodeType kind, string frozenInput)
    {
        if (!Renderers.TryGetValue(kind, out var render)) return RenderedStep.Undescribable;
        ActionFrozenNodeInput? input;
        try { input = JsonSerializer.Deserialize<ActionFrozenNodeInput>(frozenInput); }
        catch (JsonException) { return RenderedStep.Undescribable; }
        if (input is null || input.NodeType != kind) return RenderedStep.Undescribable;
        var configJson = input.Config.ValueKind == JsonValueKind.String ? input.Config.GetString()! : input.Config.GetRawText();
        var scopes = AZOA.WebAPI.Helpers.ActionSigningScopes.Required(kind, configJson);
        if (scopes is null) return RenderedStep.Undescribable;
        var rendered = await render(this, member, configJson);
        return !rendered.Approvable || scopes.Count == 0 ? rendered
            : rendered with { Facts = [.. rendered.Facts, new StepFact("Signs with your authority", string.Join(", ", scopes.Select(ScopeInWords)))] };
    }

    public static string Digest(Guid runId, Guid nodeId, ActionNodeType kind, string frozenInputHash, RenderedStep rendered)
        => OidcIds.Hash(["mcp-step-approval-v1", runId.ToString("N"), nodeId.ToString("N"), kind.ToString(), frozenInputHash, rendered.Title,
            .. rendered.Facts.Select(fact => fact.Label + "=" + fact.Value)]);

    /// <summary>The handler's own parsing: duplicate-key guard, then the kind's config type with the executor's strict options.</summary>
    private static Task<RenderedStep> Typed<T>(ActionNodeType kind, string configJson, Func<T, Task<RenderedStep>> render) where T : new()
    {
        var registered = ActionNodeConfigRegistry.GetConfigType(kind);
        if ((registered is not null && registered != typeof(T)) || ActionNodeConfigRegistry.HasDuplicateKeys(configJson)
            || !ActionNodeConfig.TryDeserialize<T>(configJson, kind.ToString(), out var config, out _))
            return Task.FromResult(RenderedStep.Undescribable);
        return render(config);
    }

    private async Task<RenderedStep> NftTransferAsync(Guid member, TransferNodeConfig config)
    {
        var request = config.Request;
        if (request.FeeAuthorization is not null || config.NftId == Guid.Empty) return RenderedStep.Undescribable;
        var recipient = (await users.GetByIdAsync(request.TargetUserId)).Result;
        var from = request.WalletId == Guid.Empty ? null : (await wallets.GetAsync(request.WalletId, member)).Result;
        if (recipient is null || from is null) return RenderedStep.Undescribable;
        var toYou = request.TargetUserId == member;
        return new($"Send NFT {Short(config.NftId.ToString())} to {(toYou ? "yourself" : recipient.Username)}",
        [
            new("Asset", $"NFT {config.NftId}"),
            new("To", $"{recipient.Username} ({(toYou ? "you" : "not you")})"),
            new("From wallet", $"{from.Label ?? "unnamed"} · {Chain(from)} · {from.Address}"),
            new("Memo", request.Memo ?? "none"),
        ], true);
    }

    private async Task<RenderedStep> LoanOpenAsync(Guid member, LoanOpenNodeConfig c)
    {
        if (string.IsNullOrWhiteSpace(c.Principal) || string.IsNullOrWhiteSpace(c.CurrencyCode)) return RenderedStep.Undescribable;
        async Task<string?> PartyAsync(Guid? id) => id is null ? "not set"
            : (await users.GetByIdAsync(id.Value)).Result is { } user ? $"{user.Username} ({(id == member ? "you" : "not you")})" : null;
        var borrower = await PartyAsync(c.BorrowerUserId);
        var lender = await PartyAsync(c.LenderUserId);
        string? parent = c.ParentHolonId is null ? "none"
            : (await holons.GetAsync(c.ParentHolonId.Value, member)).Result is { } holon ? $"{c.ParentHolonId} ({holon.Name})" : null;
        if (borrower is null || lender is null || parent is null) return RenderedStep.Undescribable;
        return new($"Open a ledger owing {c.Principal} base units of {c.CurrencyCode}",
        [
            new("Amount owed (base units)", c.Principal), new("Currency", c.CurrencyCode), new("Currency kind", c.CurrencyKind ?? "not set"),
            new("Borrower", borrower), new("Lender", lender), new("Filed under record", parent),
            new("Ledger name (as written in the workflow)", c.Name ?? "none"), new("Description (as written in the workflow)", c.Description ?? "none"),
            new("Reference (as written in the workflow)", c.Reference ?? "none"),
        ], true);
    }

    private async Task<RenderedStep> WalletAsync(string verb, Guid member, Guid walletId)
    {
        if (walletId == Guid.Empty || (await wallets.GetAsync(walletId, member)).Result is not { } wallet) return RenderedStep.Undescribable;
        return new($"{verb} {wallet.Label ?? "unnamed"} ({wallet.ChainType} {Short(wallet.Address)})",
            [new("Wallet", wallet.Label ?? "unnamed"), new("Chain", Chain(wallet)), new("Address", wallet.Address)], true);
    }

    private async Task<RenderedStep> VoteAsync(Guid member, GovernanceVoteNodeConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Option) || (await holons.GetAsync(config.ProposalHolonId, member)).Result is not { } proposal)
            return RenderedStep.Undescribable;
        return new($"Vote \"{config.Option}\" on proposal {Short(config.ProposalHolonId.ToString())}",
            [new("Proposal", config.ProposalHolonId.ToString()), new("Proposal name (set by its author)", proposal.Name), new("Your vote", config.Option)], true);
    }

    private async Task<RenderedStep> HolonAsync(string verb, Guid member, Guid holonId, Guid? parent)
    {
        if (holonId == Guid.Empty || (await holons.GetAsync(holonId, member)).Result is not { } holon) return RenderedStep.Undescribable;
        List<StepFact> facts = [new("Record", holonId.ToString()), new("Record name (set by its author)", holon.Name), new("Owner", holon.UserId == member ? "you" : "not you")];
        if (parent is { } p)
        {
            if (p == Guid.Empty || (await holons.GetAsync(p, member)).Result is not { } target) return RenderedStep.Undescribable;
            facts.Add(new("New parent record", $"{p} ({target.Name})"));
        }
        return new($"{verb} record {Short(holonId.ToString())}", facts, true);
    }

    private static string Chain(AZOA.WebAPI.Interfaces.IWallet wallet) => wallet.Simulated ? $"{wallet.ChainType} (simulated, no real value)" : wallet.ChainType;

    private static string ScopeInWords(string scope) => scope switch
    {
        "transfer:sign" => "send assets from your wallets",
        _ => scope,
    };

    private static string Short(string? value) => value is null ? "?" : value.Length <= 12 ? value : $"{value[..6]}…{value[^4..]}";
}
