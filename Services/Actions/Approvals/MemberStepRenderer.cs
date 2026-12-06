using System.Text.Json;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Services.Actions.Handlers;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>One fact the node states about a step, generated from its typed, frozen config. <c>FreeText</c> marks long author text shown in full in a scrollable block.</summary>
public sealed record StepFact(string Label, string Value, bool FreeText = false);

/// <summary>What the member approves: a node-authored title and facts, and whether it can be approved here at all.</summary>
public sealed record RenderedStep(string Title, IReadOnlyList<StepFact> Facts, bool Approvable, string? Link = null)
{
    public static readonly RenderedStep Undescribable =
        new("This step cannot be described, so it cannot be approved here", [], false);

    /// <summary>A subtree step over more records than can be listed honestly.</summary>
    public static readonly RenderedStep TooLarge =
        new("This step touches too many records to describe (more than 500), so it cannot be approved here", [], false);
}

/// <summary>
/// Describes a parked member step from the SAME typed config its handler executes: the frozen (binding-resolved) config passes a
/// duplicate-key guard and is deserialised into the kind's config type with the handler's own <see cref="ActionNodeConfig.TryDeserialize{T}"/>
/// (<see cref="ActionNodeConfig.StrictOptions"/>). Facts cover every config property (<see cref="Coverage"/>) and every reference
/// must resolve, or the step is not approvable. See Services/Actions/Approvals/AGENTS.md §renderer.
/// </summary>
public sealed partial class MemberStepRenderer(IWalletManager wallets, IHolonManager holons, IUserStore users, INftStore nfts, IWalletStore walletStore, IElectorateCounter electorate)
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
            [typeof(NftTransferNodeConfig)] = (["NftId", "Request.TargetUserId", "Request.WalletId", "Request.Memo", "Request.FeeAuthorization"], []),
            [typeof(NftBurnNodeConfig)] = (["NftId", "WalletId", "FeeAuthorization"], []),
            [typeof(NftMintRequest)] = (["WalletId", "Name", "Description", "ChainId", "MetadataUri", "FeeAuthorization", "ProtocolCostAuthorization", "TokenId", "ImageUri", "ExternalUri", "Metadata"], []),
            [typeof(GrantNodeConfig)] = (["Request", "HolonId"], []),
            [typeof(WalletUpdateNodeConfig)] = (["WalletId", "Model.Label", "Model.IsDefault"], []),
            [typeof(HolonUpdateNodeConfig)] = (["HolonId", "Model.Name", "Model.Description", "Model.ParentHolonId", "Model.ProviderName", "Model.ChainId", "Model.AssetType",
                "Model.TokenId", "Model.Metadata", "Model.PeerHolonIds", "Model.IsActive", "Model.IsPublic"], []),
            [typeof(HolonInteractNodeConfig)] = (["HolonId", "Request.AddPeerHolonIds", "Request.RemovePeerHolonIds", "Request.NewParentHolonId", "Request.SetMetadata", "Request.RemoveMetadataKeys"], []),
            [typeof(HolonPropagateNodeConfig)] = (["HolonId", "Request.Property", "Request.Value", "Request.IncludeSelf"], []),
            [typeof(HolonCloneNodeConfig)] = (["HolonId", "Request.Name", "Request.IncludeSubtree", "Request.NewParentId"], []),
            [typeof(GovernanceProposalCreateNodeConfig)] = (["Name", "Description", "ParentHolonId", "Options", "MinimumVotes", "OpensAt", "ClosesAt", "UniquenessScope"], []),
            [typeof(GovernanceTallyNodeConfig)] = (["ProposalHolonId"], []),
            [typeof(LoanRepaymentRecordNodeConfig)] = (["LoanHolonId", "Amount", "EntryKind", "Reference"], []),
        };

    private delegate Task<RenderedStep> Renderer(MemberStepRenderer self, Guid member, string configJson);

    /// <summary>Kind -> the config type its renderer parses (the handler's own type) and the renderer.</summary>
    private static readonly IReadOnlyDictionary<ActionNodeType, (Type ConfigType, Renderer Render)> Renderers = BuildRenderers();

    private static Dictionary<ActionNodeType, (Type, Renderer)> BuildRenderers()
    {
        var table = new Dictionary<ActionNodeType, (Type, Renderer)>();
        void Add<T>(ActionNodeType kind, Func<MemberStepRenderer, Guid, T, Task<RenderedStep>> render) where T : new()
            => table[kind] = (typeof(T), (self, member, json) => Typed<T>(kind, json, config => render(self, member, config)));

        Add<IdConfig>(ActionNodeType.WalletDelete, (self, member, c) => self.DeleteWalletAsync(member, c.Id));
        Add<WalletSetDefaultNodeConfig>(ActionNodeType.WalletSetDefault, (self, member, c) => self.WalletAsync("Make default wallet", member, c.WalletId));
        Add<WalletUpdateNodeConfig>(ActionNodeType.WalletUpdate, (self, member, c) => self.WalletUpdateAsync(member, c));
        Add<IdConfig>(ActionNodeType.HolonDelete, (self, member, c) => self.HolonAsync("Delete", member, c.Id, null));
        Add<HolonMoveNodeConfig>(ActionNodeType.HolonMoveSubtree, (self, member, c) => self.HolonAsync("Move", member, c.HolonId, c.NewParentId));
        Add<HolonUpdateNodeConfig>(ActionNodeType.HolonUpdate, (self, member, c) => self.HolonUpdateAsync(member, c));
        Add<HolonInteractNodeConfig>(ActionNodeType.HolonInteract, (self, member, c) => self.HolonInteractAsync(member, c));
        Add<HolonPropagateNodeConfig>(ActionNodeType.HolonPropagate, (self, member, c) => self.HolonPropagateAsync(member, c));
        Add<IdConfig>(ActionNodeType.HolonCompose, (self, member, c) => self.HolonComposeAsync(member, c.Id));
        Add<HolonCloneNodeConfig>(ActionNodeType.HolonClone, (self, member, c) => self.HolonCloneAsync(member, c));
        Add<LoanOpenNodeConfig>(ActionNodeType.LoanOpen, (self, member, c) => self.LoanOpenAsync(member, c));
        Add<LoanRepaymentRecordNodeConfig>(ActionNodeType.LoanRepaymentRecord, (self, member, c) => self.LoanRepaymentAsync(member, c));
        Add<GovernanceVoteNodeConfig>(ActionNodeType.GovernanceVote, (self, member, c) => self.VoteAsync(member, c));
        Add<GovernanceProposalCreateNodeConfig>(ActionNodeType.GovernanceProposalCreate, (self, member, c) => self.ProposalCreateAsync(member, c));
        Add<GovernanceTallyNodeConfig>(ActionNodeType.GovernanceTally, (self, member, c) => self.TallyAsync(member, c));
        Add<TransferNodeConfig>(ActionNodeType.Transfer, (self, member, c) => self.NftTransferAsync(member, c.NftId, c.Request));
        Add<NftTransferNodeConfig>(ActionNodeType.NftTransfer, (self, member, c) => self.NftTransferAsync(member, c.NftId, c.Request));
        Add<NftBurnNodeConfig>(ActionNodeType.NftBurn, (self, member, c) => self.NftBurnAsync(member, c));
        Add<NftMintRequest>(ActionNodeType.NftMint, (self, member, c) => self.MintAsync(member, c, null));
        Add<GrantNodeConfig>(ActionNodeType.Grant, (self, member, c) => self.MintAsync(member, c.Request, c.HolonId, grant: true));
        return table;
    }

    /// <summary>The config type a kind's renderer parses (null when the kind has no renderer).</summary>
    public static Type? ConfigTypeOf(ActionNodeType kind) => Renderers.TryGetValue(kind, out var entry) ? entry.ConfigType : null;

    public static IReadOnlyCollection<ActionNodeType> DescribableKinds => Renderers.Keys.ToList();

    /// <summary>Member kinds that are deliberately not approvable here, each with its reason (<see cref="MemberStepExplanations"/>).</summary>
    public static IReadOnlySet<ActionNodeType> NotApprovableHere => MemberStepExplanations.Kinds;

    public async Task<RenderedStep> RenderAsync(Guid member, ActionNodeType kind, string frozenInput)
    {
        if (MemberStepExplanations.For(kind) is { } cannot) return cannot;
        if (!Renderers.TryGetValue(kind, out var entry)) return RenderedStep.Undescribable;
        var render = entry.Render;
        ActionFrozenNodeInput? input;
        try { input = JsonSerializer.Deserialize<ActionFrozenNodeInput>(frozenInput); }
        catch (JsonException) { return RenderedStep.Undescribable; }
        if (input is null || input.NodeType != kind) return RenderedStep.Undescribable;
        var configJson = input.Config.ValueKind == JsonValueKind.String ? input.Config.GetString()! : input.Config.GetRawText();
        var scopes = AZOA.WebAPI.Helpers.ActionSigningScopes.Required(kind, configJson);
        if (scopes is null) return RenderedStep.Undescribable;
        RenderedStep rendered;
        try { rendered = await render(this, member, configJson); }
        catch (NotDescribable) { return RenderedStep.Undescribable; }
        catch (TooLarge) { return RenderedStep.TooLarge; }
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
    private async Task<RenderedStep> NftTransferAsync(Guid member, Guid nftId, NftTransferRequest request)
    {
        if (request.FeeAuthorization is not null || nftId == Guid.Empty) return RenderedStep.Undescribable;
        if ((await nfts.GetUserNFTByIdAsync(nftId)).Result is not { } nft || nft.UserId != member) return RenderedStep.Undescribable;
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
            new("Asset", $"{T(nft.Name ?? "unnamed")} · token {nft.TokenId} · collection {nft.NFTContractAddress} · id {nftId}"),
            new("Chain", simulated ? $"{nft.ChainType} (simulated, no real value)" : nft.ChainType),
            new("Owned by you", "yes"),
            new("From wallet", $"{T(from.Label ?? "unnamed")} · {from.Address} · id {request.WalletId}"),
            new("Fees", Fees("the transfer", simulated)),
            new("Memo", FullText(request.Memo ?? "none"), FreeText: true),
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

    /// <summary>Delete or move: an ordinary record the member owns, and the owned records under it that are also affected (listed by fingerprint).</summary>
    private async Task<RenderedStep> HolonAsync(string verb, Guid member, Guid holonId, Guid? parent)
    {
        var holon = await OwnedOrdinaryHolonAsync(member, holonId);
        var under = await OrdinaryOwnedDescendantsAsync(member, holonId);
        List<StepFact> facts = [new("Record", holonId.ToString()), new("Record name (set by its author)", T(holon.Name)), new("Owner", "you"), new("Record type", TypeOf(holon)),
            new("Records under it (also affected)", Count(under.Count)), SetFact(under.Select(record => record.Id))];
        if (parent is { } p)
        {
            var target = await OwnedHolonAsync(member, p);
            facts.Add(new("New parent record", $"{p} ({T(target.Name)})"));
        }
        return new($"{verb} record {Short(holonId.ToString())}", facts, true);
    }

    private static string Chain(AZOA.WebAPI.Interfaces.IWallet wallet) => wallet.Simulated ? $"{wallet.ChainType} (simulated, no real value)" : wallet.ChainType;

    private static string ScopeInWords(string scope) => scope switch
    {
        "transfer:sign" => "send assets from your wallets",
        "nft:mint" => "create NFTs in your wallets",
        "nft:burn" => "burn NFTs from your wallets",
        _ => scope,
    };

    private static string T(string? value) => AZOA.WebAPI.Helpers.DisplayText.Clean(value);

    /// <summary>Thrown by a renderer when a value cannot be shown exactly: the step becomes <see cref="RenderedStep.Undescribable"/>.</summary>
    private sealed class NotDescribable : Exception;

    /// <summary>
    /// The fee line. Without a carried fee approval only a zero PLATFORM fee quote proceeds (NftNativeFeePolicy.IsAuthorized); that says nothing
    /// about the chain's own network fees or minimum balance, so a live chain says they may apply and the simulated chain says it has none.
    /// </summary>
    private static string Fees(string what, bool simulated) => simulated
        ? $"Platform fee: none ({what} only goes ahead when the platform quote is zero). Simulated chain: no network fee"
        : $"Platform fee: none ({what} only goes ahead when the platform quote is zero). Network fees and the chain's minimum balance may apply";

    private static string Short(string? value) => value is null ? "?" : value.Length <= 12 ? value : $"{value[..6]}…{value[^4..]}";
}
