using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions.Handlers;
using AZOA.WebAPI.Services.Governance;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>Record (holon), governance and wallet-update renderers. See Services/Actions/Approvals/AGENTS.md §renderer and §claims.</summary>
public sealed partial class MemberStepRenderer
{
    private const int MaxListedItems = 12;
    private const int MaxWalkedRecords = 500;
    private const string SetFactLabel = "Affected records (fingerprint)";

    /// <summary>The set of affected records is more than can be listed honestly.</summary>
    private sealed class TooLarge : Exception;

    /// <summary>A short value the step WRITES (name, label, provider, chain, token id, metadata value): shown in full, never summarised; over the cap or unclean refuses the step.</summary>
    private static string Written(string? value, int limit = 200)
    {
        if (value is null) return "empty";
        if (value.Length > limit || !AZOA.WebAPI.Helpers.DisplayText.IsClean(value)) throw new NotDescribable();
        return value.Length == 0 ? "empty" : $"“{value}”";
    }

    /// <summary>A link the step writes: http(s) only (data:, javascript: and the rest refuse the step), shown in full with its host called out.</summary>
    private static string LinkText(string? value)
    {
        if (value is null || value.Length > 500 || !AZOA.WebAPI.Helpers.DisplayText.IsClean(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new NotDescribable();
        return $"{value} (host: {uri.IdnHost})";
    }

    /// <summary>Long free text the step writes: the whole cleaned text (line breaks as spaces), plus how many hidden characters were left out.</summary>
    private static string FullText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "empty";
        var flat = value.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
        var cleaned = AZOA.WebAPI.Helpers.DisplayText.Clean(flat, int.MaxValue);
        var hidden = flat.Length - cleaned.Length;
        return hidden > 0 ? $"{cleaned} ({Count(hidden)} hidden or control characters not shown)" : cleaned;
    }

    /// <summary>A value that is already stored (the "old" side of a change): cleaned, summarised by size when long.</summary>
    private static string Stored(string? value)
        => string.IsNullOrEmpty(value) ? "empty" : value.Length > 64 ? $"{Count(value.Length)} characters" : $"“{T(value)}”";

    /// <summary>An identifier or key the step uses verbatim (a metadata key, a propagate property): exact or undescribable.</summary>
    private static string Exact(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 64 && AZOA.WebAPI.Helpers.DisplayText.IsClean(value) ? value : throw new NotDescribable();

    private static string Change(string? current, string? next) => $"{Stored(current)} → {Written(next)}";

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string TypeOf(IHolon holon) => string.IsNullOrEmpty(holon.AssetType) ? "ordinary record" : $"system record: {T(holon.AssetType)}";

    private static IEnumerable<StepFact> RecordFacts(IHolon holon)
        => [new("Record", $"{T(holon.Name)} · id {holon.Id}"), new("Record type", TypeOf(holon))];

    /// <summary>Binds the digest to WHICH records are affected, not only how many: a swapped set of the same size changes it.</summary>
    private static StepFact SetFact(IEnumerable<Guid> ids)
    {
        var sorted = ids.Distinct().OrderBy(id => id).ToList();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(',', sorted))))[..16];
        return new(SetFactLabel, $"{hash} ({Count(sorted.Count)} records)");
    }

    private async Task<IHolon> OwnedHolonAsync(Guid member, Guid id)
        => id != Guid.Empty && (await holons.GetAsync(id, member))?.Result is { } holon && holon.UserId == member ? holon : throw new NotDescribable();

    private async Task<IHolon> ReadableHolonAsync(Guid member, Guid id)
        => id != Guid.Empty && (await holons.GetAsync(id, member))?.Result is { } holon ? holon : throw new NotDescribable();

    /// <summary>The member's own record, and only an ordinary one: system records (loan ledgers, elections, memberships) are never changed by an assistant's run.</summary>
    private async Task<IHolon> OwnedOrdinaryHolonAsync(Guid member, Guid id)
        => await OwnedHolonAsync(member, id) is { AssetType: null or "" } holon ? holon : throw new NotDescribable();

    /// <summary>Everything under a record, level by level with the member's read scope; more than <see cref="MaxWalkedRecords"/> records is too large to describe.</summary>
    private async Task<IReadOnlyList<IHolon>> DescendantsAsync(Guid member, Guid id)
    {
        var found = new List<IHolon>();
        var seen = new HashSet<Guid> { id };
        var queue = new Queue<Guid>([id]);
        while (queue.Count > 0)
        {
            var answer = await holons.GetChildrenAsync(queue.Dequeue(), member);
            if (answer is { IsError: true }) throw new NotDescribable();
            foreach (var child in answer?.Result ?? [])
            {
                if (!seen.Add(child.Id)) continue;
                if (found.Count >= MaxWalkedRecords) throw new TooLarge();
                found.Add(child);
                queue.Enqueue(child.Id);
            }
        }
        return found;
    }

    /// <summary>The records under <paramref name="id"/> that the member owns; any of them being a system record refuses the step.</summary>
    private async Task<IReadOnlyList<IHolon>> OrdinaryOwnedDescendantsAsync(Guid member, Guid id)
    {
        var owned = (await DescendantsAsync(member, id)).Where(record => record.UserId == member).ToList();
        return owned.Any(record => !string.IsNullOrEmpty(record.AssetType)) ? throw new NotDescribable() : owned;
    }

    private static string Ids(IReadOnlyCollection<Guid> ids)
        => ids.Count > MaxListedItems ? throw new NotDescribable() : string.Join(", ", ids);

    /// <summary>One fact per metadata key the step sets (old value -> new value); more than <see cref="MaxListedItems"/> keys cannot be enumerated.</summary>
    private static void MetadataChanges(List<StepFact> facts, IHolon holon, IDictionary<string, string>? set, IReadOnlyCollection<string>? remove)
    {
        if ((set?.Count ?? 0) + (remove?.Count ?? 0) > MaxListedItems) throw new NotDescribable();
        foreach (var (key, value) in set ?? new Dictionary<string, string>())
            facts.Add(new($"Sets field “{Exact(key)}”", $"{Stored(holon.Metadata.GetValueOrDefault(key))} → {Written(value, 500)}"));
        foreach (var key in remove ?? [])
            facts.Add(new($"Removes field “{Exact(key)}”", holon.Metadata.TryGetValue(key, out var old) ? $"{Stored(old)} → removed" : "not set now, so nothing changes"));
    }

    /// <summary>Why a run started through the connector may not change this record at all (null when it may). Checked at admission by the engine and again by the renderer.</summary>
    public async Task<string?> ReservedTargetRefusalAsync(Guid member, ActionNodeType kind, string? configJson)
    {
        const string Reason = "A run started through the MCP connector cannot change or remove system records (loan ledgers, elections, memberships, typed records); only ordinary records.";
        Guid? target = null;
        var subtree = false;
        string? newType = null;
        switch (kind)
        {
            case ActionNodeType.HolonUpdate when ActionNodeConfig.TryDeserialize<HolonUpdateNodeConfig>(configJson, kind.ToString(), out var update, out _):
                (target, newType) = (update.HolonId, update.Model?.AssetType); break;
            case ActionNodeType.HolonInteract when ActionNodeConfig.TryDeserialize<HolonInteractNodeConfig>(configJson, kind.ToString(), out var interact, out _):
                target = interact.HolonId; break;
            case ActionNodeType.HolonPropagate when ActionNodeConfig.TryDeserialize<HolonPropagateNodeConfig>(configJson, kind.ToString(), out var propagate, out _):
                (target, subtree) = (propagate.HolonId, true); break;
            case ActionNodeType.HolonClone when ActionNodeConfig.TryDeserialize<HolonCloneNodeConfig>(configJson, kind.ToString(), out var clone, out _):
                (target, subtree) = (clone.HolonId, clone.Request?.IncludeSubtree == true); break;
            case ActionNodeType.HolonDelete when ActionNodeConfig.TryDeserialize<IdConfig>(configJson, kind.ToString(), out var delete, out _):
                (target, subtree) = (delete.Id, true); break;
            case ActionNodeType.HolonMoveSubtree when ActionNodeConfig.TryDeserialize<HolonMoveNodeConfig>(configJson, kind.ToString(), out var move, out _):
                (target, subtree) = (move.HolonId, true); break;
            default: return null;
        }
        if (!string.IsNullOrWhiteSpace(newType)) return Reason;
        if (target is not { } id || id == Guid.Empty) return null;
        if ((await holons.GetAsync(id, member))?.Result is not { } holon) return null;
        if (!string.IsNullOrEmpty(holon.AssetType)) return Reason;
        try
        {
            return subtree && (await DescendantsAsync(member, id)).Any(record => record.UserId == member && !string.IsNullOrEmpty(record.AssetType)) ? Reason : null;
        }
        catch (TooLarge) { return null; } // too large to describe: the member cannot approve it, so it parks as not approvable
        catch (NotDescribable) { return null; }
    }

    /// <summary>Mirrors HolonManager.UpdateAsync: owner-only; each non-null field is written; metadata merges key by key; peers are replaced.</summary>
    private async Task<RenderedStep> HolonUpdateAsync(Guid member, HolonUpdateNodeConfig config)
    {
        var holon = await OwnedOrdinaryHolonAsync(member, config.HolonId);
        var model = config.Model ?? throw new NotDescribable();
        if (!string.IsNullOrWhiteSpace(model.AssetType)) throw new NotDescribable(); // an assistant's run never gives a record a system type
        List<StepFact> changes = [];
        void Field(string label, string? current, string? next) { if (next is not null) changes.Add(new(label, Change(current, next))); }
        Field("Name", holon.Name, model.Name);
        if (model.Description is not null) changes.Add(new("Description", $"{Stored(holon.Description)} → {FullText(model.Description)}", FreeText: true));
        if (model.ParentHolonId is { } parentId)
        {
            var parent = await OwnedHolonAsync(member, parentId);
            changes.Add(new("Moves under", $"{holon.ParentHolonId?.ToString() ?? "top level"} → {parentId} ({T(parent.Name)})"));
        }
        Field("Provider", holon.ProviderName, model.ProviderName);
        Field("Chain", holon.ChainId, model.ChainId);
        Field("Token id", holon.TokenId, model.TokenId);
        MetadataChanges(changes, holon, model.Metadata, null);
        if (model.PeerHolonIds is { } peers)
        {
            var added = peers.Distinct().Except(holon.PeerHolonIds).ToList();
            var removed = holon.PeerHolonIds.Except(peers).ToList();
            changes.Add(new("Peer records (replaced as a list)", $"{Count(holon.PeerHolonIds.Count)} → {Count(peers.Distinct().Count())}"));
            if (added.Count > 0) changes.Add(new("Adds peer records", Ids(added)));
            if (removed.Count > 0) changes.Add(new("Removes peer records", Ids(removed)));
        }
        if (model.IsActive is { } active) changes.Add(new("Active", $"{YesNo(holon.IsActive)} → {YesNo(active)}"));
        if (model.IsPublic is { } isPublic) changes.Add(new("Public (anyone can read and copy it)", $"{YesNo(holon.IsPublic)} → {YesNo(isPublic)}"));
        if (changes.Count == 0 || changes.Count > MaxListedItems + 12) throw new NotDescribable();
        return new($"Change {Count(changes.Count)} field(s) of record {Short(holon.Id.ToString())}",
            [new("Action", "Update this record. Only the fields below change"), .. RecordFacts(holon), .. changes], true);
    }

    /// <summary>Mirrors HolonManager.InteractAsync: owner-only; reparent, add/remove peers, set/remove metadata keys.</summary>
    private async Task<RenderedStep> HolonInteractAsync(Guid member, HolonInteractNodeConfig config)
    {
        var holon = await OwnedOrdinaryHolonAsync(member, config.HolonId);
        var request = config.Request ?? throw new NotDescribable();
        List<StepFact> changes = [];
        if (request.NewParentHolonId is { } parentId)
        {
            var parent = await OwnedHolonAsync(member, parentId);
            changes.Add(new("Moves under", $"{holon.ParentHolonId?.ToString() ?? "top level"} → {parentId} ({T(parent.Name)})"));
        }
        var adds = request.AddPeerHolonIds ?? [];
        var removes = request.RemovePeerHolonIds ?? [];
        if (adds.Count > 0) changes.Add(new("Adds peer records", Ids(adds)));
        if (removes.Count > 0) changes.Add(new("Removes peer records", Ids(removes)));
        MetadataChanges(changes, holon, request.SetMetadata, request.RemoveMetadataKeys);
        if (changes.Count == 0) throw new NotDescribable();
        return new($"Change {Count(changes.Count)} thing(s) on record {Short(holon.Id.ToString())}",
            [new("Action", "Adjust this record's links and fields. Only the items below change"), .. RecordFacts(holon), .. changes], true);
    }

    /// <summary>Mirrors HolonManager.PropagateAsync: the root (when IncludeSelf) and every descendant the caller owns; others are skipped.</summary>
    private async Task<RenderedStep> HolonPropagateAsync(Guid member, HolonPropagateNodeConfig config)
    {
        var holon = await OwnedOrdinaryHolonAsync(member, config.HolonId);
        var request = config.Request ?? throw new NotDescribable();
        var property = Exact(request.Property);
        var owned = await OrdinaryOwnedDescendantsAsync(member, config.HolonId);
        var affected = request.IncludeSelf ? owned.Append(holon).ToList() : [.. owned];
        if (affected.Count == 0) throw new NotDescribable();
        var effect = property.Equals("IsActive", StringComparison.OrdinalIgnoreCase)
            ? $"sets “active” to {YesNo(request.Value)}"
            : $"writes the field “propagated_{property}” as {YesNo(request.Value)}";
        return new($"Change {Count(affected.Count)} record(s) under {Short(holon.Id.ToString())}",
            [new("Action", $"On each record below, {effect}"), .. RecordFacts(holon), new("Property", property),
             new("Records changed", $"{Count(affected.Count)} ({(request.IncludeSelf ? "this record and " : "not this record, only ")}{Count(owned.Count)} you own beneath it)"),
             SetFact(affected.Select(record => record.Id)), new("Records owned by others beneath it", "left alone")], true);
    }

    /// <summary>Mirrors HolonManager.ComposeAsync: a read-only summary of the subtree handed to the assistant, field for field (HolonComposition).</summary>
    private async Task<RenderedStep> HolonComposeAsync(Guid member, Guid id)
    {
        var holon = await ReadableHolonAsync(member, id);
        var under = await DescendantsAsync(member, id);
        return new($"Let the assistant read a summary of record {Short(id.ToString())} and what is under it",
            [new("Action", "Read only. Nothing is changed"), .. RecordFacts(holon), new("Owner", holon.UserId == member ? "you" : "another member (a public record)"),
             new("Records under it", Count(under.Count)), SetFact(under.Select(record => record.Id)),
             new("What the assistant receives", "The record's name; how many records are directly under it and in total; how deep the tree goes; the record types and chain ids present; "
                + "the metadata field NAMES with how many records use each (not their values); whether all are active; and the earliest created and latest modified dates")], true);
    }

    /// <summary>Mirrors HolonManager.CloneAsync: a copy owned by the caller of a readable record, optionally with its readable subtree.</summary>
    private async Task<RenderedStep> HolonCloneAsync(Guid member, HolonCloneNodeConfig config)
    {
        var holon = await ReadableHolonAsync(member, config.HolonId);
        if (!string.IsNullOrEmpty(holon.AssetType)) throw new NotDescribable();
        var request = config.Request ?? throw new NotDescribable();
        var parent = request.NewParentId is { } parentId ? (parentId, await OwnedHolonAsync(member, parentId)) : ((Guid, IHolon)?)null;
        var under = request.IncludeSubtree ? await DescendantsAsync(member, config.HolonId) : [];
        if (under.Any(record => !string.IsNullOrEmpty(record.AssetType))) throw new NotDescribable();
        var others = under.Count(record => record.UserId != member) + (holon.UserId == member ? 0 : 1);
        return new($"Copy record {Short(holon.Id.ToString())}{(request.IncludeSubtree ? $" and {Count(under.Count)} record(s) under it" : "")}",
            [new("Action", "Create a copy that you own"), .. RecordFacts(holon),
             new("Original owned by", holon.UserId == member ? "you" : "another member (a public template)"),
             new("Name of the copy", request.Name is null ? $"“{T(holon.Name)} (Copy)” (the original's name)" : Written(request.Name)),
             new("Records under it", request.IncludeSubtree ? $"copied too ({Count(under.Count)})" : "not copied"),
             SetFact(under.Select(record => record.Id).Append(holon.Id)),
             new("Records copied that belong to other members", $"{Count(others)} of these are other members' public records"),
             new("Filed under", parent is { } target ? $"{target.Item1} ({T(target.Item2.Name)})" : "top level")], true);
    }

    /// <summary>Mirrors ConsumerGovernanceService.CreateAsync (:25-80): a public election whose electorate is the tenant's members, fixed at creation.</summary>
    private async Task<RenderedStep> ProposalCreateAsync(Guid member, GovernanceProposalCreateNodeConfig config)
    {
        var options = config.Options ?? throw new NotDescribable();
        if (string.IsNullOrWhiteSpace(config.Name) || options.Count is < 2 or > MaxListedItems || config.ClosesAt is not { } closes) throw new NotDescribable();
        IHolon? parent = config.ParentHolonId is { } parentId ? await OwnedHolonAsync(member, parentId) : null;
        var scope = Exact(config.UniquenessScope ?? "Tenant");
        var voters = await electorate.CountAsync(member, CancellationToken.None);
        return new($"Open a public vote with {Count(options.Count)} options for {Count(voters)} voters",
        [
            new("Action", "Create a vote that members of your tenant can take part in"),
            new("Name (as written in the workflow)", Written(config.Name, 500)),
            new("Description (as written in the workflow)", FullText(config.Description), FreeText: true),
            new("Options", string.Join(" · ", options.Select(option => Written(option)))),
            new("Minimum votes", Count(config.MinimumVotes)),
            new("Opens", config.OpensAt is { } opens ? opens.ToString("u", CultureInfo.InvariantCulture) : "when this step runs"),
            new("Closes", closes.ToString("u", CultureInfo.InvariantCulture)),
            new("Who can vote", $"{Count(voters)} member(s) of your tenant right now; that list is fixed when the proposal is created"),
            new("One vote per", scope),
            new("Filed under record", parent is null ? "none" : $"{parent.Id} ({T(parent.Name)})"),
            new("Visibility", "The proposal record is public"),
            new("Works only if", "your account administers a tenant; otherwise the step fails and nothing is created"),
        ], true);
    }

    /// <summary>Mirrors ConsumerGovernanceService.FinalizeAsync: records the final count of a closed vote; only the proposal's creator may.</summary>
    private async Task<RenderedStep> TallyAsync(Guid member, GovernanceTallyNodeConfig config)
    {
        var proposal = await OwnedHolonAsync(member, config.ProposalHolonId);
        if (proposal.AssetType != ConsumerGovernanceHolonTypes.ProposalAssetType) throw new NotDescribable();
        proposal.Metadata.TryGetValue(ConsumerGovernanceHolonTypes.ProposalMetadata.ClosesAt, out var closes);
        proposal.Metadata.TryGetValue(ConsumerGovernanceHolonTypes.ProposalMetadata.Status, out var status);
        proposal.Metadata.TryGetValue("electorateCount", out var voters);
        return new($"Count the votes on proposal {Short(proposal.Id.ToString())}",
            [new("Action", "Count the votes and record the result"), new("Proposal", proposal.Id.ToString()),
             new("Proposal name (set by its author)", T(proposal.Name)), new("Status now", T(status ?? "unknown")),
             new("Voting closes", T(closes ?? "unknown")), new("Eligible voters (fixed at creation)", T(voters ?? "unknown")),
             new("Before it closes", "The step fails and nothing is recorded"),
             new("Re-running", "Once a result is recorded, running again returns the recorded result")], true);
    }

    /// <summary>Mirrors WalletManager.UpdateAsync: owner-only; a new label, and/or default for its chain (the previous default stops being default).</summary>
    private async Task<RenderedStep> WalletUpdateAsync(Guid member, WalletUpdateNodeConfig config)
    {
        if (config.WalletId == Guid.Empty || (await wallets.GetAsync(config.WalletId, member))?.Result is not { } wallet || wallet.UserId != member) throw new NotDescribable();
        var model = config.Model ?? throw new NotDescribable();
        List<StepFact> changes = [];
        if (model.Label is not null) changes.Add(new("Label", Change(wallet.Label, model.Label)));
        if (model.IsDefault is { } isDefault)
        {
            changes.Add(new($"Default wallet for {T(wallet.ChainType)}", $"{YesNo(wallet.IsDefault)} → {YesNo(isDefault)}"));
            if (isDefault && !wallet.IsDefault) changes.Add(new("Previous default wallet", "stops being the default"));
        }
        if (changes.Count == 0) throw new NotDescribable();
        return new($"Change wallet {T(wallet.Label ?? "unnamed")} ({wallet.ChainType} {Short(wallet.Address)})",
            [new("Action", "Update this wallet's label or default setting. Funds and keys are not touched"),
             new("Wallet", $"{T(wallet.Label ?? "unnamed")} · id {wallet.Id}"), new("Chain", Chain(wallet)), new("Address", wallet.Address),
             .. changes], true);
    }
}
