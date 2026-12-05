using System.Text.Json;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>One fact the node states about a step, generated from its frozen input.</summary>
public sealed record StepFact(string Label, string Value);

/// <summary>What the member approves: a node-authored title and facts, and whether it can be approved here at all.</summary>
public sealed record RenderedStep(string Title, IReadOnlyList<StepFact> Facts, bool Approvable)
{
    public static readonly RenderedStep Undescribable =
        new("This step cannot be described, so it cannot be approved here", [], false);
}

/// <summary>
/// Describes a parked member step from its FROZEN input, never from author-written text; see Services/McpConnector/AGENTS.md
/// §approval. Every <see cref="McpStepClass.Member"/> kind has an entry (asserted by a test); anything else is not approvable.
/// </summary>
public sealed class McpStepRenderer(IWalletManager wallets, IHolonManager holons, IUserStore users)
{
    private delegate Task<RenderedStep> Renderer(McpStepRenderer self, Guid member, JsonElement config, ActionNodeType kind);

    private static readonly IReadOnlyDictionary<ActionNodeType, Renderer> Renderers = new Dictionary<ActionNodeType, Renderer>
    {
        [ActionNodeType.Transfer] = (self, member, config, _) => self.NftMoveAsync("Send", member, config),
        [ActionNodeType.NftTransfer] = (self, member, config, _) => self.NftMoveAsync("Send", member, config),
        [ActionNodeType.Refund] = (self, member, config, _) => self.NftMoveAsync("Refund", member, config),
        [ActionNodeType.WalletDelete] = (self, member, config, _) => self.WalletAsync("Delete wallet", member, IdOf(config, "id")),
        [ActionNodeType.WalletSetDefault] = (self, member, config, _) => self.WalletAsync("Make default wallet", member, IdOf(config, "walletId")),
        [ActionNodeType.WalletUpdate] = (self, member, config, _) => self.WalletAsync("Change wallet", member, IdOf(config, "walletId") ?? IdOf(config, "id"), Parameters(config)),
        [ActionNodeType.WalletCreate] = (_, _, config, _) => Task.FromResult(new RenderedStep(
            $"Add a {Text(config, "chainType") ?? "?"} wallet {Short(Text(config, "address"))}",
            [new("Chain", Text(config, "chainType") ?? "not set"), new("Address", Text(config, "address") ?? "not set"),
             new("Becomes default", Bool(config, "isDefault") ? "yes" : "no")], Text(config, "address") is not null)),
        [ActionNodeType.GovernanceVote] = (self, member, config, _) => self.VoteAsync(member, config),
        [ActionNodeType.LoanOpen] = (_, _, config, _) => Task.FromResult(new RenderedStep(
            $"Open a ledger of {Money(config, "principal")} {Text(config, "currencyCode")}",
            [new("Amount owed", $"{Money(config, "principal")} {Text(config, "currencyCode")}"), new("Recorded in", "your account"),
             new("Moves money", "no — it records a debt")], Text(config, "principal") is not null)),
        [ActionNodeType.LoanRepaymentRecord] = (self, member, config, _) => self.LedgerAsync(member, config),
        [ActionNodeType.HolonDelete] = (self, member, config, _) => self.HolonAsync("Delete", member, IdOf(config, "id"), null),
        [ActionNodeType.HolonMoveSubtree] = (self, member, config, _) => self.HolonAsync("Move", member, IdOf(config, "holonId"), IdOf(config, "newParentId")),
        [ActionNodeType.HolonUpdate] = (self, member, config, _) => self.HolonAsync("Change", member, IdOf(config, "holonId"), null, Parameters(Child(config, "model"))),
        // The remaining member kinds: every frozen parameter verbatim, plus the signing permission in words.
        [ActionNodeType.HolonInteract] = Generic, [ActionNodeType.HolonPropagate] = Generic, [ActionNodeType.HolonCompose] = Generic,
        [ActionNodeType.HolonClone] = Generic, [ActionNodeType.GovernanceProposalCreate] = Generic, [ActionNodeType.GovernanceTally] = Generic,
        [ActionNodeType.ActionGraphBundleGenerate] = Generic, [ActionNodeType.ActionGraphBundleDeploy] = Generic,
        [ActionNodeType.NftMint] = Generic, [ActionNodeType.NftBurn] = Generic, [ActionNodeType.Swap] = Generic, [ActionNodeType.Grant] = Generic,
        [ActionNodeType.FungibleTokenCreate] = Generic, [ActionNodeType.Bridge] = Generic, [ActionNodeType.Back] = Generic,
        [ActionNodeType.CredentialRevoke] = Generic, [ActionNodeType.Hold] = Generic, [ActionNodeType.Release] = Generic,
        [ActionNodeType.HoldRefund] = Generic, [ActionNodeType.ReleaseIntoHold] = Generic,
    };

    /// <summary>Kinds this renderer can describe (a test asserts it covers every member kind).</summary>
    public static IReadOnlyCollection<ActionNodeType> DescribableKinds => Renderers.Keys.ToList();

    /// <summary>Renders the frozen input; any kind without a renderer, or unreadable input, is not approvable.</summary>
    public async Task<RenderedStep> RenderAsync(Guid member, ActionNodeType kind, string frozenInput)
    {
        if (!Renderers.TryGetValue(kind, out var render)) return RenderedStep.Undescribable;
        ActionFrozenNodeInput? input;
        try { input = JsonSerializer.Deserialize<ActionFrozenNodeInput>(frozenInput); }
        catch (JsonException) { return RenderedStep.Undescribable; }
        if (input is null || input.NodeType != kind) return RenderedStep.Undescribable;
        var config = input.Config.ValueKind == JsonValueKind.String && JsonDocument.Parse(input.Config.GetString()!) is { } nested
            ? nested.RootElement.Clone() : input.Config;
        var rendered = await render(this, member, config, kind);
        var scopes = ActionSigningScopes.Required(kind, config.GetRawText()) ?? [];
        return scopes.Count == 0 ? rendered
            : rendered with { Facts = [.. rendered.Facts, new StepFact("Signs with your authority", string.Join(", ", scopes.Select(ScopeInWords)))] };
    }

    /// <summary>Digest binding an approval to exactly what was shown: run, step, kind, frozen-input hash and the rendered facts.</summary>
    public static string Digest(Guid runId, Guid nodeId, ActionNodeType kind, string frozenInputHash, RenderedStep rendered)
        => OidcIds.Hash(["mcp-step-approval-v1", runId.ToString("N"), nodeId.ToString("N"), kind.ToString(), frozenInputHash, rendered.Title,
            .. rendered.Facts.Select(fact => fact.Label + "=" + fact.Value)]);

    private static Task<RenderedStep> Generic(McpStepRenderer _, Guid __, JsonElement config, ActionNodeType kind)
        => Task.FromResult(new RenderedStep($"{Words(kind)} with the parameters below", Parameters(config), true));

    private async Task<RenderedStep> NftMoveAsync(string verb, Guid member, JsonElement config)
    {
        var request = Child(config, "request");
        var target = IdOf(request, "targetUserId");
        var recipient = target is { } id ? (await users.GetByIdAsync(id)).Result : null;
        var from = IdOf(request, "walletId") is { } walletId ? (await wallets.GetAsync(walletId, member)).Result : null;
        var nft = IdOf(config, "nftId");
        if (nft is null || recipient is null) return RenderedStep.Undescribable;
        var toYou = target == member;
        return new($"{verb} NFT {Short(nft.ToString())} to {(toYou ? "yourself" : recipient.Username)}",
        [
            new("Asset", $"NFT {nft}"),
            new("To", $"{recipient.Username} ({(toYou ? "you" : "not you")})"),
            new("From wallet", from is null ? "a wallet that is not yours" : $"{from.Label ?? "unnamed"} · {from.ChainType} · {from.Address}"),
        ], from is not null);
    }

    private async Task<RenderedStep> WalletAsync(string verb, Guid member, Guid? walletId, IReadOnlyList<StepFact>? extra = null)
    {
        if (walletId is null || (await wallets.GetAsync(walletId.Value, member)).Result is not { } wallet) return RenderedStep.Undescribable;
        return new($"{verb} {wallet.Label ?? "unnamed"} ({wallet.ChainType} {Short(wallet.Address)})",
            [new("Wallet", wallet.Label ?? "unnamed"), new("Chain", wallet.Simulated ? $"{wallet.ChainType} (simulated, no real value)" : wallet.ChainType), new("Address", wallet.Address), .. extra ?? []], true);
    }

    private async Task<RenderedStep> VoteAsync(Guid member, JsonElement config)
    {
        if (IdOf(config, "proposalHolonId") is not { } proposal || (await holons.GetAsync(proposal, member)).Result is not { } holon)
            return RenderedStep.Undescribable;
        var choice = Text(config, "option") ?? "?";
        return new($"Vote \"{choice}\" on proposal {Short(proposal.ToString())}",
            [new("Proposal", $"{proposal}"), new("Proposal record name (set by its author)", holon.Name), new("Your choice", choice)], true);
    }

    private async Task<RenderedStep> LedgerAsync(Guid member, JsonElement config)
    {
        var ledger = IdOf(config, "loanHolonId");
        var known = ledger is { } id && (await holons.GetAsync(id, member)).Result is not null;
        return new($"Record a payment of {Money(config, "amount")} against ledger {Short(ledger?.ToString())}",
            [new("Amount", Money(config, "amount")), new("Ledger", ledger?.ToString() ?? "from an earlier step"), new("Moves money", "no — it records a payment")],
            ledger is null || known);
    }

    private async Task<RenderedStep> HolonAsync(string verb, Guid member, Guid? holonId, Guid? parent, IReadOnlyList<StepFact>? extra = null)
    {
        if (holonId is null || (await holons.GetAsync(holonId.Value, member)).Result is not { } holon) return RenderedStep.Undescribable;
        List<StepFact> facts = [new("Record", holonId.Value.ToString()), new("Record name (set by its author)", holon.Name), new("Owner", holon.UserId == member ? "you" : "not you")];
        if (parent is { } p) facts.Add(new("New parent record", p.ToString()));
        return new($"{verb} record {Short(holonId.Value.ToString())}", [.. facts, .. extra ?? []], true);
    }

    private static IReadOnlyList<StepFact> Parameters(JsonElement config)
        => config.ValueKind != JsonValueKind.Object ? [new("Parameters", config.GetRawText())]
            : config.EnumerateObject().Select(property => new StepFact(property.Name,
                property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText())).ToList();

    private static string ScopeInWords(string scope) => scope switch
    {
        "transfer:sign" => "send assets from your wallets",
        "nft:mint" => "mint NFTs as you",
        "nft:burn" => "destroy NFTs you hold",
        "swap:sign" => "swap assets in your wallets",
        "token:create:sign" => "create tokens as you",
        "credential:revoke:sign" => "revoke credentials as you",
        _ => scope,
    };

    private static string Words(ActionNodeType kind)
        => string.Concat(kind.ToString().Select((c, i) => i > 0 && char.IsUpper(c) ? " " + char.ToLowerInvariant(c) : c.ToString()));

    private static JsonElement Child(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.EnumerateObject().FirstOrDefault(p => p.NameEquals(name) || string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: not JsonValueKind.Undefined } found
            ? found.Value : default;

    private static string? Text(JsonElement element, string name) => Child(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool Bool(JsonElement element, string name) => Child(element, name).ValueKind == JsonValueKind.True;

    private static Guid? IdOf(JsonElement element, string name) => Guid.TryParse(Text(element, name), out var id) ? id : null;

    private static string Money(JsonElement element, string name)
        => decimal.TryParse(Text(element, name), out var cents) ? (cents / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "an amount from an earlier step";

    private static string Short(string? value) => value is null ? "?" : value.Length <= 12 ? value : $"{value[..6]}…{value[^4..]}";
}
