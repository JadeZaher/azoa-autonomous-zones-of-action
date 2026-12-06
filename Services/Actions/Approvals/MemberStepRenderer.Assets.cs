using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Services.Lending;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>NFT mint/burn and loan-ledger renderers. See Services/Actions/Approvals/AGENTS.md §renderer.</summary>
public sealed partial class MemberStepRenderer
{
    /// <summary>Mirrors NftManager.BurnAsync: the member's NFT, burned from the member's wallet on the same chain; a carried fee approval is not described.</summary>
    private async Task<RenderedStep> NftBurnAsync(Guid member, NftBurnNodeConfig config)
    {
        if (config.FeeAuthorization is not null || config.NftId == Guid.Empty) return RenderedStep.Undescribable;
        if ((await nfts.GetUserNFTByIdAsync(config.NftId)).Result is not { } nft || nft.UserId != member) return RenderedStep.Undescribable;
        var from = (await walletStore.GetByIdAsync(config.WalletId)).Result;
        if (from is null || from.UserId != member || !from.ChainType.Equals(nft.ChainType, StringComparison.OrdinalIgnoreCase)) return RenderedStep.Undescribable;
        var simulated = SimulatedChainLabel.IsChain(nft.ChainType);
        return new($"Permanently burn an NFT on {nft.ChainType}",
        [
            new("Action", "Burn (permanently destroy) an NFT"),
            new("Asset", $"{T(nft.Name ?? "unnamed")} · token {nft.TokenId} · collection {nft.NFTContractAddress} · id {config.NftId}"),
            new("From wallet", $"{T(from.Label ?? "unnamed")} · {from.Address} · id {config.WalletId}"),
            new("Chain", simulated ? $"{nft.ChainType} (simulated, no real value)" : nft.ChainType),
            new("Owned by you", "yes"),
            new("Fees", Fees("the burn", simulated)),
        ], true);
    }

    /// <summary>Mirrors NftManager.MintAsync (and Grant, which mints then links the new asset to a record): minted into the member's own wallet.</summary>
    private async Task<RenderedStep> MintAsync(Guid member, NftMintRequest request, Guid? holonId, bool grant = false)
    {
        if (request is null || request.FeeAuthorization is not null || request.ProtocolCostAuthorization is not null || string.IsNullOrWhiteSpace(request.Name)
            || string.IsNullOrWhiteSpace(request.MetadataUri) || !string.IsNullOrWhiteSpace(request.TokenId)) return RenderedStep.Undescribable; // NftLifecycleService refuses a mint without a metadata link or with an imported token id
        var wallet = (await walletStore.GetByIdAsync(request.WalletId)).Result;
        if (wallet is null || wallet.UserId != member || !wallet.ChainType.Equals(request.ChainId, StringComparison.OrdinalIgnoreCase)) return RenderedStep.Undescribable;
        var linked = holonId is { } linkId ? (linkId, await OwnedHolonAsync(member, linkId)) : ((Guid, AZOA.WebAPI.Interfaces.IHolon)?)null;
        var metadataKeys = request.Metadata ?? [];
        if (metadataKeys.Count > MaxListedItems) throw new NotDescribable();
        List<StepFact> facts =
        [
            new("Action", "Create (mint) a new NFT"),
            new("Name (as written in the workflow)", Written(request.Name)),
            new("Created in your wallet", $"{T(wallet.Label ?? "unnamed")} · {wallet.Address} · id {request.WalletId}"),
            new("Chain", Chain(wallet)),
            new("Description (as written in the workflow)", FullText(request.Description), FreeText: true),
        ];
        facts.Add(new("Metadata link", LinkText(request.MetadataUri)));
        if (request.ImageUri is not null) facts.Add(new("Image link", LinkText(request.ImageUri)));
        if (request.ExternalUri is not null) facts.Add(new("External link", LinkText(request.ExternalUri)));
        foreach (var (key, value) in metadataKeys) facts.Add(new($"Attribute “{Exact(key)}”", Written(value, 500)));
        if (linked is { } link) facts.Add(new("Then linked to your record", $"{link.Item1} ({T(link.Item2.Name)}): its token id and chain are overwritten with the new asset's"));
        facts.Add(new("Fees", Fees("the mint", SimulatedChainLabel.IsChain(wallet.ChainType))));
        return new(grant ? $"Create an NFT in your wallet {Short(wallet.Address)} and link it to a record" : $"Create an NFT in your wallet {Short(wallet.Address)}", facts, true);
    }

    /// <summary>Mirrors LoanRepaymentRecordNodeHandler: a ledger row on the member's own loan record; no money moves.</summary>
    private async Task<RenderedStep> LoanRepaymentAsync(Guid member, LoanRepaymentRecordNodeConfig config)
    {
        var kind = LoanLedgerEntryKind.Repayment;
        if (config.LoanHolonId == Guid.Empty || (!string.IsNullOrWhiteSpace(config.EntryKind) && !LoanHolonTypes.TryParseEntryKind(config.EntryKind, out kind))
            || kind == LoanLedgerEntryKind.Disbursement) return RenderedStep.Undescribable;
        var (snapshot, _) = await LoanLedgerReader.TryLoadAsync(holons, config.LoanHolonId, member);
        if (snapshot is null) return RenderedStep.Undescribable;
        LoanBalanceTotals totals;
        try { totals = LoanBalanceProjection.Compute(snapshot.Loan, snapshot.Entries); }
        catch (LoanLedgerFormatException) { return RenderedStep.Undescribable; }
        if (!RailAmount.TryParse(config.Amount, totals.Principal.Dimension, out var amount) || amount.IsZero || amount.BaseUnits > totals.Outstanding.BaseUnits)
            return RenderedStep.Undescribable;
        var after = totals.Outstanding.BaseUnits - amount.BaseUnits;
        var statusAfter = after.IsZero ? (kind == LoanLedgerEntryKind.Repayment && totals.TotalWrittenOff.IsZero ? "Repaid" : "WrittenOff") : "Open";
        var currency = totals.Principal.Dimension.IsFiat ? $"{T(totals.Principal.Dimension.Code)} (fiat)" : $"chain asset {T(totals.Principal.Dimension.Code)}";
        return new($"Record a {LoanHolonTypes.ToText(kind)} of {amount.ToBaseUnitString()} base units on a loan",
        [
            new("Action", $"Add a {LoanHolonTypes.ToText(kind)} line to this loan's ledger. No money moves"),
            new("Loan record", $"{T(snapshot.Loan.Name)} · id {snapshot.Loan.Id}"),
            new("Amount (base units)", amount.ToBaseUnitString()),
            new("Currency", currency),
            new("Owed now → after", $"{totals.Outstanding.ToBaseUnitString()} → {after.ToString(System.Globalization.CultureInfo.InvariantCulture)}"),
            new("Reference (as written in the workflow)", Written(config.Reference)),
            new("Also changes", $"the loan record's status field, now {totals.Status}, to {statusAfter} once this line is added (MirrorStatusAsync)"),
        ], true);
    }
}
