using System.Text.Json;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions.Handlers;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.Actions.Approvals;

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
/// must resolve, or the step is not approvable. See Services/Actions/Approvals/AGENTS.md §renderer.
/// </summary>
public sealed class MemberStepRenderer(IWalletManager wallets, IHolonManager holons, IUserStore users, INftStore nfts, IWalletStore walletStore)
{
    /// <summary>
    /// For each config type a renderer reads: the property paths it renders, and those declared not to affect the action.
    /// <c>ActionStepPolicyTests.Every_config_property_of_a_rendered_kind_is_rendered_or_declared_irrelevant</c> enumerates each type's
    /// properties against this table, so a new config field breaks the test until someone decides.
    /// </summary>
    public static readonly IReadOnlyDictionary<Type, (string[] Rendered, string[] DoesNotAffectTheAction)> Coverage =
        new Dictionary<Type, (string[], string[])>
        {
            [typeof(IdConfig)] = (["Id"], []),
            [typeof(WalletSetDefaultNodeConfig)] = (["WalletId"], []),
            [typeof(HolonMoveNodeConfig)] = (["HolonId", "NewParentId"], []),
            [typeof(LoanOpenNodeConfig)] = (["Principal", "CurrencyCode", "CurrencyKind", "Name", "Description", "ParentHolonId", "BorrowerUserId", "LenderUserId", "Reference"], []),
            [typeof(GovernanceVoteNodeConfig)] = (["ProposalHolonId", "Option"], []),
            // A present FeeAuthorization makes the step not approvable here (see NftTransferAsync), so it is covered.
            [typeof(TransferNodeConfig)] = (["NftId", "Request.TargetUserId", "Request.WalletId", "Request.Memo", "Request.FeeAuthorization"], []),
        };

    private delegate Task<RenderedStep> Renderer(MemberStepRenderer self, Guid member, string configJson);

    private static readonly IReadOnlyDictionary<ActionNodeType, Renderer> Renderers = new Dictionary<ActionNodeType, Renderer>
    {
        [ActionNodeType.WalletDelete] = (self, member, json) => Typed<IdConfig>(ActionNodeType.WalletDelete, json, c => self.DeleteWalletAsync(member, c.Id)),
        [ActionNodeType.WalletSetDefault] = (self, member, json) => Typed<WalletSetDefaultNodeConfig>(ActionNodeType.WalletSetDefault, json, c => self.WalletAsync("Make default wallet", member, c.WalletId)),
        [ActionNodeType.HolonDelete] = (self, member, json) => Typed<IdConfig>(ActionNodeType.HolonDelete, json, c => self.HolonAsync("Delete", member, c.Id, null)),
        [ActionNodeType.HolonMoveSubtree] = (self, member, json) => Typed<HolonMoveNodeConfig>(ActionNodeType.HolonMoveSubtree, json, c => self.HolonAsync("Move", member, c.HolonId, c.NewParentId)),
        [ActionNodeType.LoanOpen] = (self, member, json) => Typed<LoanOpenNodeConfig>(ActionNodeType.LoanOpen, json, c => self.LoanOpenAsync(member, c)),
        [ActionNodeType.GovernanceVote] = (self, member, json) => Typed<GovernanceVoteNodeConfig>(ActionNodeType.GovernanceVote, json, c => self.VoteAsync(member, c)),
        [ActionNodeType.Transfer] = (self, member, json) => Typed<TransferNodeConfig>(ActionNodeType.Transfer, json, c => self.NftTransferAsync(member, c)),
    };

    /// <summary>
    /// Member kinds with no renderer yet: NOT approvable on the approval page (the member can stop the run). A renderer built from
    /// that kind's own handler inputs must be added first. Refund, for example, acts on the source transfer resolved from earlier
    /// executions, not on its request fields, so it must not reuse the transfer renderer.
    /// </summary>
    public static readonly IReadOnlySet<ActionNodeType> NotApprovableHere = new HashSet<ActionNodeType>
    {
        ActionNodeType.Refund, ActionNodeType.NftTransfer, ActionNodeType.WalletUpdate,
        // WalletCreate takes an author-supplied address the node cannot prove a key for; never approvable on the approval page.
        ActionNodeType.WalletCreate, ActionNodeType.LoanRepaymentRecord,
        ActionNodeType.HolonUpdate, ActionNodeType.HolonInteract, ActionNodeType.HolonPropagate, ActionNodeType.HolonCompose,
        ActionNodeType.HolonClone, ActionNodeType.GovernanceProposalCreate, ActionNodeType.GovernanceTally,
        ActionNodeType.ActionGraphBundleGenerate, ActionNodeType.ActionGraphBundleDeploy, ActionNodeType.NftMint, ActionNodeType.NftBurn,
        ActionNodeType.Swap, ActionNodeType.Grant, ActionNodeType.FungibleTokenCreate, ActionNodeType.Bridge, ActionNodeType.Back,
        ActionNodeType.CredentialRevoke, ActionNodeType.Hold, ActionNodeType.Release, ActionNodeType.HoldRefund, ActionNodeType.ReleaseIntoHold,
        ActionNodeType.BlockchainExecute,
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
        if (scopes.Count > 0 && rendered.Approvable)
            rendered = rendered with { Facts = [.. rendered.Facts, new StepFact("Signs with your authority", string.Join(", ", scopes.Select(ScopeInWords)))] };
        // Fail closed: what the member approves (and the device signs) must need no cleaning at all. A raw address, token id or
        // symbol carrying control, bidi or newline characters could forge a line, so such a step is not approvable here.
        return rendered.Approvable && !(AZOA.WebAPI.Helpers.DisplayText.IsClean(rendered.Title)
                && rendered.Facts.All(fact => AZOA.WebAPI.Helpers.DisplayText.IsClean(fact.Label) && AZOA.WebAPI.Helpers.DisplayText.IsClean(fact.Value)))
            ? RenderedStep.Undescribable : rendered;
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

    /// <summary>Mirrors <c>NftManager.TransferAsync</c>: same NFT row, same source-wallet check, same destination pick (the recipient's
    /// first wallet on the NFT's chain), and the fee rule for a missing authorization (only a zero-fee quote proceeds).</summary>
    private async Task<RenderedStep> NftTransferAsync(Guid member, TransferNodeConfig config)
    {
        var request = config.Request;
        if (request.FeeAuthorization is not null || config.NftId == Guid.Empty) return RenderedStep.Undescribable;
        if ((await nfts.GetUserNFTByIdAsync(config.NftId)).Result is not { } nft || nft.UserId != member) return RenderedStep.Undescribable;
        var from = (await walletStore.GetByIdAsync(request.WalletId)).Result;
        if (from is null || from.UserId != member || !from.ChainType.Equals(nft.ChainType, StringComparison.OrdinalIgnoreCase)) return RenderedStep.Undescribable;
        var recipient = (await users.GetByIdAsync(request.TargetUserId)).Result;
        var destination = (await walletStore.GetByUserAsync(request.TargetUserId)).Result?
            .FirstOrDefault(wallet => wallet.ChainType.Equals(nft.ChainType, StringComparison.OrdinalIgnoreCase));
        if (recipient is null || destination is null) return RenderedStep.Undescribable;
        var toYou = request.TargetUserId == member;
        var simulated = AZOA.WebAPI.Core.SimulatedChainLabel.IsChain(nft.ChainType);
        return new($"Send an NFT to {(toYou ? "your own wallet" : T(recipient.Username))} at {Short(destination.Address)} ({nft.ChainType})",
        [
            new("To", toYou ? $"you (another of your wallets) · member {request.TargetUserId}" : $"{T(recipient.Username)} (another member) · member {request.TargetUserId}"),
            new("Destination address", destination.Address),
            new("Asset", $"{T(nft.Name ?? "unnamed")} · token {nft.TokenId} · collection {nft.NFTContractAddress} · id {config.NftId}"),
            new("Chain", simulated ? $"{nft.ChainType} (simulated, no real value)" : nft.ChainType),
            new("Owned by you", "yes"),
            new("From wallet", $"{T(from.Label ?? "unnamed")} · {from.Address} · id {request.WalletId}"),
            new("Fees paid by", "nobody: without a fee approval the transfer only goes ahead when the network charges no fee"),
            new("Memo", T(request.Memo ?? "none")),
        ], true);
    }

    private async Task<RenderedStep> LoanOpenAsync(Guid member, LoanOpenNodeConfig c)
    {
        if (string.IsNullOrWhiteSpace(c.Principal) || string.IsNullOrWhiteSpace(c.CurrencyCode)) return RenderedStep.Undescribable;
        async Task<string?> PartyAsync(Guid? id) => id is null ? "not set"
            : (await users.GetByIdAsync(id.Value)).Result is { } user ? $"{T(user.Username)} ({(id == member ? "you" : "not you")}) · member {id}" : null;
        var borrower = await PartyAsync(c.BorrowerUserId);
        var lender = await PartyAsync(c.LenderUserId);
        string? parent = c.ParentHolonId is null ? "none"
            : (await holons.GetAsync(c.ParentHolonId.Value, member)).Result is { } holon ? $"{c.ParentHolonId} ({T(holon.Name)})" : null;
        if (borrower is null || lender is null || parent is null) return RenderedStep.Undescribable;
        return new($"Open a ledger owing {T(c.Principal)} base units of {T(c.CurrencyCode)}",
        [
            new("Amount owed (base units)", c.Principal), new("Currency", T(c.CurrencyCode)), new("Currency kind", T(c.CurrencyKind ?? "not set")),
            new("Borrower", borrower), new("Lender", lender), new("Filed under record", parent),
            new("Ledger name (as written in the workflow)", T(c.Name ?? "none")), new("Description (as written in the workflow)", T(c.Description ?? "none")),
            new("Reference (as written in the workflow)", T(c.Reference ?? "none")),
        ], true);
    }

    /// <summary>WalletManager.DeleteAsync removes the row, and with it any custodial key: say what is still in the wallet and what happens to it.</summary>
    private async Task<RenderedStep> DeleteWalletAsync(Guid member, Guid walletId)
    {
        if (walletId == Guid.Empty || (await walletStore.GetByIdAsync(walletId)).Result is not { } wallet || wallet.UserId != member) return RenderedStep.Undescribable;
        if ((await wallets.GetPortfolioAsync(walletId, member)).Result is not { } holdings) return RenderedStep.Undescribable;
        var custodial = !string.IsNullOrEmpty(wallet.EncryptedPrivateKey);
        var holds = holdings.Balance > 0 || holdings.Nfts.Count > 0;
        var contents = $"{holdings.Balance} {holdings.Symbol} and {holdings.Nfts.Count} NFT(s)";
        return new(holds ? $"This wallet still holds {contents}: delete {T(wallet.Label ?? "it")}?" : $"Delete empty wallet {T(wallet.Label ?? "unnamed")} ({Short(wallet.Address)})",
        [
            new("Wallet", $"{T(wallet.Label ?? "unnamed")} · id {walletId}"), new("Chain", Chain(wallet)), new("Address", wallet.Address),
            new("Holds (as AZOA knows it)", contents),
            new("Key", custodial
                ? "AZOA holds this wallet's key; deleting the wallet deletes the key, so anything still in it can no longer be moved"
                : "You hold this wallet's key; AZOA only forgets the address"),
        ], true);
    }

    private async Task<RenderedStep> WalletAsync(string verb, Guid member, Guid walletId)
    {
        if (walletId == Guid.Empty || (await wallets.GetAsync(walletId, member)).Result is not { } wallet) return RenderedStep.Undescribable;
        return new($"{verb} {T(wallet.Label ?? "unnamed")} ({wallet.ChainType} {Short(wallet.Address)})",
            [new("Wallet", $"{T(wallet.Label ?? "unnamed")} · id {walletId}"), new("Chain", Chain(wallet)), new("Address", wallet.Address)], true);
    }

    private async Task<RenderedStep> VoteAsync(Guid member, GovernanceVoteNodeConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Option) || (await holons.GetAsync(config.ProposalHolonId, member)).Result is not { } proposal)
            return RenderedStep.Undescribable;
        return new($"Vote \"{T(config.Option)}\" on proposal {Short(config.ProposalHolonId.ToString())}",
            [new("Proposal", config.ProposalHolonId.ToString()), new("Proposal name (set by its author)", T(proposal.Name)), new("Your vote", T(config.Option))], true);
    }

    private async Task<RenderedStep> HolonAsync(string verb, Guid member, Guid holonId, Guid? parent)
    {
        if (holonId == Guid.Empty || (await holons.GetAsync(holonId, member)).Result is not { } holon) return RenderedStep.Undescribable;
        List<StepFact> facts = [new("Record", holonId.ToString()), new("Record name (set by its author)", T(holon.Name)), new("Owner", holon.UserId == member ? "you" : "not you")];
        // Subtree operations act on everything under the record: the count is part of the digest, and execution re-renders it.
        if ((await holons.GetDescendantsAsync(holonId, member)).Result is not { } descendants) return RenderedStep.Undescribable;
        facts.Add(new("Records under it (also affected)", descendants.Count().ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (parent is { } p)
        {
            if (p == Guid.Empty || (await holons.GetAsync(p, member)).Result is not { } target) return RenderedStep.Undescribable;
            facts.Add(new("New parent record", $"{p} ({T(target.Name)})"));
        }
        return new($"{verb} record {Short(holonId.ToString())}", facts, true);
    }

    private static string Chain(AZOA.WebAPI.Interfaces.IWallet wallet) => wallet.Simulated ? $"{wallet.ChainType} (simulated, no real value)" : wallet.ChainType;

    private static string ScopeInWords(string scope) => scope switch
    {
        "transfer:sign" => "send assets from your wallets",
        _ => scope,
    };

    private static string T(string? value) => AZOA.WebAPI.Helpers.DisplayText.Clean(value);

    private static string Short(string? value) => value is null ? "?" : value.Length <= 12 ? value : $"{value[..6]}…{value[^4..]}";
}
