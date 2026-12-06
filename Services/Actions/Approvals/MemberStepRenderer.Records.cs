using System.Globalization;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions.Handlers;
using AZOA.WebAPI.Services.Governance;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>Record (holon), governance and wallet-update renderers. See Services/Actions/Approvals/AGENTS.md §renderer.</summary>
public sealed partial class MemberStepRenderer
{
    private const int MaxListedItems = 12;

    /// <summary>A value the step will WRITE: shown exactly when short and clean, summarised by size when long, otherwise the step is undescribable.</summary>
    private static string Written(string? value, int limit = 64)
    {
        if (value is null) return "empty";
        if (value.Length > limit) return $"{value.Length.ToString(CultureInfo.InvariantCulture)} characters";
        if (!AZOA.WebAPI.Helpers.DisplayText.IsClean(value)) throw new NotDescribable();
        return value.Length == 0 ? "empty" : $"“{value}”";
    }

    /// <summary>A value that is already stored: cleaned for display, summarised by size when long.</summary>
    private static string Stored(string? value)
        => string.IsNullOrEmpty(value) ? "empty" : value.Length > 64 ? $"{value.Length.ToString(CultureInfo.InvariantCulture)} characters" : $"“{T(value)}”";

    /// <summary>An identifier or key the step uses verbatim (a metadata key, a property name): exact or undescribable.</summary>
    private static string Exact(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 64 && AZOA.WebAPI.Helpers.DisplayText.IsClean(value) ? value : throw new NotDescribable();

    private static string Change(string? current, string? next) => $"{Stored(current)} → {Written(next)}";

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static StepFact RecordFact(IHolon holon) => new("Record", $"{T(holon.Name)} · id {holon.Id}");

    private async Task<IHolon> OwnedHolonAsync(Guid member, Guid id)
        => id != Guid.Empty && (await holons.GetAsync(id, member))?.Result is { } holon && holon.UserId == member ? holon : throw new NotDescribable();

    private async Task<IHolon> ReadableHolonAsync(Guid member, Guid id)
        => id != Guid.Empty && (await holons.GetAsync(id, member))?.Result is { } holon ? holon : throw new NotDescribable();

    private async Task<IReadOnlyList<IHolon>> DescendantsAsync(Guid member, Guid id)
        => (await holons.GetDescendantsAsync(id, member))?.Result?.ToList() ?? throw new NotDescribable();

    private static string Ids(IReadOnlyCollection<Guid> ids)
        => ids.Count > MaxListedItems ? throw new NotDescribable() : string.Join(", ", ids);

    /// <summary>One fact per metadata key the step sets (old value -> new value); more than <see cref="MaxListedItems"/> keys cannot be enumerated.</summary>
    private static void MetadataChanges(List<StepFact> facts, IHolon holon, IDictionary<string, string>? set, IReadOnlyCollection<string>? remove)
    {
        if ((set?.Count ?? 0) + (remove?.Count ?? 0) > MaxListedItems) throw new NotDescribable();
        foreach (var (key, value) in set ?? new Dictionary<string, string>())
            facts.Add(new($"Sets field “{Exact(key)}”", Change(holon.Metadata.GetValueOrDefault(key), value)));
        foreach (var key in remove ?? [])
            facts.Add(new($"Removes field “{Exact(key)}”", holon.Metadata.TryGetValue(key, out var old) ? $"{Stored(old)} → removed" : "not set now, so nothing changes"));
    }

    /// <summary>Mirrors HolonManager.UpdateAsync: owner-only; each non-null field is written; metadata merges key by key; peers are replaced.</summary>
    private async Task<RenderedStep> HolonUpdateAsync(Guid member, HolonUpdateNodeConfig config)
    {
        var holon = await OwnedHolonAsync(member, config.HolonId);
        var model = config.Model ?? throw new NotDescribable();
        List<StepFact> changes = [];
        void Field(string label, string? current, string? next) { if (next is not null) changes.Add(new(label, Change(current, next))); }
        Field("Name", holon.Name, model.Name);
        Field("Description", holon.Description, model.Description);
        if (model.ParentHolonId is { } parentId)
        {
            var parent = await OwnedHolonAsync(member, parentId);
            changes.Add(new("Moves under", $"{holon.ParentHolonId?.ToString() ?? "top level"} → {parentId} ({T(parent.Name)})"));
        }
        Field("Provider", holon.ProviderName, model.ProviderName);
        Field("Chain", holon.ChainId, model.ChainId);
        Field("Record type", holon.AssetType, model.AssetType);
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
            [new("Action", "Update this record. Only the fields below change"), RecordFact(holon), .. changes,
             new("Undo", "Change the fields back yourself; the current values are shown above")], true);
    }

    /// <summary>Mirrors HolonManager.InteractAsync: owner-only; reparent, add/remove peers, set/remove metadata keys.</summary>
    private async Task<RenderedStep> HolonInteractAsync(Guid member, HolonInteractNodeConfig config)
    {
        var holon = await OwnedHolonAsync(member, config.HolonId);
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
            [new("Action", "Adjust this record's links and fields. Only the items below change"), RecordFact(holon), .. changes,
             new("Undo", "Change them back yourself; the current values are shown above")], true);
    }

    /// <summary>Mirrors HolonManager.PropagateAsync: the root (when IncludeSelf) and every descendant the caller owns; others are skipped.</summary>
    private async Task<RenderedStep> HolonPropagateAsync(Guid member, HolonPropagateNodeConfig config)
    {
        var holon = await OwnedHolonAsync(member, config.HolonId);
        var request = config.Request ?? throw new NotDescribable();
        var property = Exact(request.Property);
        var owned = (await DescendantsAsync(member, config.HolonId)).Count(descendant => descendant.UserId == member);
        var total = owned + (request.IncludeSelf ? 1 : 0);
        if (total == 0) throw new NotDescribable();
        var effect = property.Equals("IsActive", StringComparison.OrdinalIgnoreCase)
            ? $"sets “active” to {YesNo(request.Value)}"
            : $"writes the field “propagated_{property}” as {YesNo(request.Value)}";
        return new($"Change {Count(total)} record(s) under {Short(holon.Id.ToString())}",
            [new("Action", $"On each record below, {effect}"), new("Property", property), RecordFact(holon),
             new("Records changed", $"{Count(total)} ({(request.IncludeSelf ? "this record and " : "not this record, only ")}{Count(owned)} you own beneath it)"),
             new("Records owned by others beneath it", "left alone"), new("Undo", "Run the opposite change yourself")], true);
    }

    /// <summary>Mirrors HolonManager.ComposeAsync: a read-only summary of the subtree handed to the assistant.</summary>
    private async Task<RenderedStep> HolonComposeAsync(Guid member, Guid id)
    {
        var holon = await ReadableHolonAsync(member, id);
        var under = await DescendantsAsync(member, id);
        return new($"Let the assistant read a summary of record {Short(id.ToString())} and what is under it",
            [new("Action", "Read only. Nothing is changed"), RecordFact(holon), new("Owner", holon.UserId == member ? "you" : "another member (a public record)"),
             new("Records under it", Count(under.Count)),
             new("What the assistant receives", "Counts, record types, chains, field names and dates for this record and everything under it; not the record contents")], true);
    }

    /// <summary>Mirrors HolonManager.CloneAsync: a copy owned by the caller of a readable record, optionally with its readable subtree.</summary>
    private async Task<RenderedStep> HolonCloneAsync(Guid member, HolonCloneNodeConfig config)
    {
        var holon = await ReadableHolonAsync(member, config.HolonId);
        var request = config.Request ?? throw new NotDescribable();
        var parent = request.NewParentId is { } parentId ? (parentId, await OwnedHolonAsync(member, parentId)) : ((Guid, IHolon)?)null;
        var copied = request.IncludeSubtree ? (await DescendantsAsync(member, config.HolonId)).Count : 0;
        return new($"Copy record {Short(holon.Id.ToString())}{(request.IncludeSubtree ? $" and {Count(copied)} record(s) under it" : "")}",
            [new("Action", "Create a copy that you own. The original is not changed"), RecordFact(holon),
             new("Original owned by", holon.UserId == member ? "you" : "another member (a public template)"),
             new("Name of the copy", request.Name is null ? $"“{T(holon.Name)} (Copy)” (the original's name)" : Written(request.Name)),
             new("Records under it", request.IncludeSubtree ? $"copied too ({Count(copied)})" : "not copied"),
             new("Filed under", parent is { } target ? $"{target.Item1} ({T(target.Item2.Name)})" : "top level")], true);
    }

    /// <summary>Mirrors ConsumerGovernanceService.CreateAsync: a public election with a fixed electorate; only a tenant principal can run it.</summary>
    private async Task<RenderedStep> ProposalCreateAsync(Guid member, GovernanceProposalCreateNodeConfig config)
    {
        var options = config.Options ?? throw new NotDescribable();
        if (string.IsNullOrWhiteSpace(config.Name) || options.Count is < 2 or > MaxListedItems || config.ClosesAt is not { } closes) throw new NotDescribable();
        IHolon? parent = config.ParentHolonId is { } parentId ? await OwnedHolonAsync(member, parentId) : null;
        var scope = Exact(config.UniquenessScope ?? "Tenant");
        return new($"Open a public vote with {Count(options.Count)} options",
        [
            new("Action", "Create a vote that others in your tenant can take part in"),
            new("Name (as written in the workflow)", Written(config.Name)),
            new("Description (as written in the workflow)", Written(config.Description)),
            new("Options", string.Join(" · ", options.Select(option => Written(option, 120)))),
            new("Minimum votes", Count(config.MinimumVotes)),
            new("Opens", config.OpensAt is { } opens ? opens.ToString("u", CultureInfo.InvariantCulture) : "when this step runs"),
            new("Closes", closes.ToString("u", CultureInfo.InvariantCulture)),
            new("Who can vote", "The members of your tenant at the moment it is created; that list is then fixed"),
            new("One vote per", scope),
            new("Filed under record", parent is null ? "none" : $"{parent.Id} ({T(parent.Name)})"),
            new("Visibility", "The proposal record is public"),
            new("Works only if", "your account administers a tenant; otherwise the step fails and nothing is created"),
            new("Undo", "The proposal cannot be edited once it is created"),
        ], true);
    }

    /// <summary>Mirrors ConsumerGovernanceService.FinalizeAsync: records the final count of a closed vote; only the proposal's creator may.</summary>
    private async Task<RenderedStep> TallyAsync(Guid member, GovernanceTallyNodeConfig config)
    {
        var proposal = await OwnedHolonAsync(member, config.ProposalHolonId);
        if (proposal.AssetType != ConsumerGovernanceHolonTypes.ProposalAssetType) throw new NotDescribable();
        proposal.Metadata.TryGetValue(ConsumerGovernanceHolonTypes.ProposalMetadata.ClosesAt, out var closes);
        proposal.Metadata.TryGetValue(ConsumerGovernanceHolonTypes.ProposalMetadata.Status, out var status);
        return new($"Count the votes on proposal {Short(proposal.Id.ToString())}",
            [new("Action", "Count the votes and record the result"), new("Proposal", proposal.Id.ToString()),
             new("Proposal name (set by its author)", T(proposal.Name)), new("Status now", T(status ?? "unknown")),
             new("Voting closes", T(closes ?? "unknown")),
             new("Before it closes", "The step fails and nothing is recorded"),
             new("Undo", "No. Once recorded the result is final")], true);
    }

    /// <summary>Mirrors WalletManager.UpdateAsync: owner-only; a new label, and/or default for its chain (the previous default stops being default).</summary>
    private async Task<RenderedStep> WalletUpdateAsync(Guid member, WalletUpdateNodeConfig config)
    {
        if (config.WalletId == Guid.Empty || (await wallets.GetAsync(config.WalletId, member)).Result is not { } wallet || wallet.UserId != member) throw new NotDescribable();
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
             .. changes, new("Undo", "Change them back yourself; the current values are shown above")], true);
    }
}
