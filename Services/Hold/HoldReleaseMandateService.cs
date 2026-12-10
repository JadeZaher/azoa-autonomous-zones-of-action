using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Services.Signing;

namespace AZOA.WebAPI.Services.Hold;

/// <summary>Discloses and activates one exact delayed-release mandate under current actual owner authority.</summary>
public sealed partial class HoldReleaseMandateService(IHoldReleaseMandateStore mandates, IHoldCommandStore holds,
    SigningAdmissionAuthorityFactory authorities, IBlockchainProviderFactory providers, IValueAccessService access,
    HoldRailExecutor rail, IWalletStore wallets, ILogger<HoldReleaseMandateService>? logger = null)
{
    public async Task<AZOAResult<HoldReleaseMandateOfferView>> OfferAsync(HoldReleaseMandateOfferRequest request,
        SigningCredentialWitness credential, CancellationToken ct = default)
    {
        if (request?.Terms?.Asset is null || request.RequestId == Guid.Empty || request.HoldVersion < 0)
            return Refuse<HoldReleaseMandateOfferView>("Exact release terms and request identity are required.", HoldMandateErrorCodes.InvalidRequest);
        var id = HoldReleaseMandateIdentity.Id(credential.ActorUserId, credential.TenantId, request.RequestId);
        var original = await mandates.GetOfferAsync(id, ct);
        if (original is not null)
            return original.InputHash == CanonicalJson.Hash(request) && original.ActorUserId == credential.ActorUserId.ToString("N")
                && original.TenantId == credential.TenantId?.ToString("N")
                ? AZOAResult<HoldReleaseMandateOfferView>.Success(new(id, original.RequestHash,
                    JsonSerializer.Deserialize<HoldReleaseMandateRequest>(original.RequestJson)!))
                : Refuse<HoldReleaseMandateOfferView>("This original mandate request has different immutable terms.", HoldMandateErrorCodes.ImmutableConflict);
        var hold = await holds.GetHoldAsync(request.Terms.HoldRecordId, ct);
        if (hold?.DefinitionJson is null || hold.OwnerUserId != credential.ActorUserId.ToString("N")
            || SurrealRecordGuid.ParseOptional(hold.TenantId) != credential.TenantId)
            return Refuse<HoldReleaseMandateOfferView>("The owned custody liability was not found.", AzoaErrorCodes.NotFound);
        // lazy expiry only after the ownership check; see §mandate-expiry
        if (await SettleHoldPointerAsync(hold, ct)) hold = await holds.GetHoldAsync(request.Terms.HoldRecordId, ct) ?? hold;
        if (ClassifyHold(hold, request.HoldVersion) is { } held)
            return Refuse<HoldReleaseMandateOfferView>(held.Message, held.Code);
        if (hold.DefinitionJson is not { } definitionJson)
            return Refuse<HoldReleaseMandateOfferView>("The owned custody liability was not found.", AzoaErrorCodes.NotFound);
        if (request.Terms.Asset != JsonSerializer.Deserialize<HoldDefinition>(definitionJson)!.Asset
            || request.Terms.Recipient is null || request.Terms.Recipient.OwnerUserId != SurrealRecordGuid.Parse(hold.BeneficiaryUserId))
            return Refuse<HoldReleaseMandateOfferView>("The original owned custody liability or beneficiary changed.", HoldMandateErrorCodes.TermsChanged);
        if (!await RecipientWalletBelongsAsync(request.Terms.Recipient, ct))
            return Refuse<HoldReleaseMandateOfferView>("The recipient wallet is not the beneficiary's wallet.", HoldMandateErrorCodes.RecipientMismatch);
        var ready = await access.RequireValueAccessAsync(credential.ActorUserId, credential.TenantId, ct);
        if (ready.IsError) return Refuse<HoldReleaseMandateOfferView>(ready.Message, HoldMandateErrorCodes.AuthorityMissing);
        var authority = await authorities.BindConsentAsync(credential, [AzoaScopes.TransferSign], ct);
        if (authority.IsError || authority.Result is null)
            return Refuse<HoldReleaseMandateOfferView>(authority.Message, HoldMandateErrorCodes.AuthorityMissing);
        var provider = providers.GetProvider(request.Terms.Asset.ChainType, request.Terms.Asset.Network);
        if (!provider.TryGetModule<IValueCustodyModule>(out var custody))
            return Refuse<HoldReleaseMandateOfferView>("Current complete custody costs are unavailable for this network.", HoldMandateErrorCodes.QuoteUnavailable);
        var quote = await custody!.QuoteValueCustodyAsync(new(hold.Chain, request.Terms.Asset.Network, hold.AssetId,
            hold.HoldingAddress, request.Terms.Recipient.Address, hold.Amount, hold.HoldingAddress), ct);
        if (quote.IsError || quote.Result is null)
            return Refuse<HoldReleaseMandateOfferView>(quote.Message, HoldMandateErrorCodes.QuoteUnavailable);
        if (request.Terms.ExpiresAt <= DateTimeOffset.UtcNow)
            return Refuse<HoldReleaseMandateOfferView>("The mandate's own expiry has passed.", HoldMandateErrorCodes.MandateExpired);
        var candidate = new HoldReleaseMandateRequest(request.RequestId, request.HoldVersion, request.Terms, quote.Result);
        if (!HoldReleaseMandateIdentity.ValidTerms(hold, candidate)) return RefuseTerms<HoldReleaseMandateOfferView>(hold, candidate);
        var saved = await mandates.OfferAsync(candidate, authority.Result, ct);
        return saved is null
            ? Refuse<HoldReleaseMandateOfferView>("The cost bounds, current authority or original liability changed.", HoldMandateErrorCodes.TermsChanged)
            : AZOAResult<HoldReleaseMandateOfferView>.Success(new(saved.Id, saved.RequestHash,
                JsonSerializer.Deserialize<HoldReleaseMandateRequest>(saved.RequestJson)!));
    }

    public async Task<AZOAResult<HoldReleaseMandateView>> AcceptAsync(HoldReleaseMandateAcceptance acceptance,
        SigningCredentialWitness credential, CancellationToken ct = default)
    {
        if (acceptance is null || string.IsNullOrWhiteSpace(acceptance.OfferId) || string.IsNullOrWhiteSpace(acceptance.RequestHash))
            return Refuse<HoldReleaseMandateView>("The original disclosure identity is required.", HoldMandateErrorCodes.InvalidRequest);
        var prior = await mandates.GetAsync(acceptance.OfferId, ct);
        if (prior is not null)
            return prior.ActorUserId == credential.ActorUserId.ToString("N") && prior.TenantId == credential.TenantId?.ToString("N")
                && prior.RequestHash == acceptance.RequestHash
                ? AZOAResult<HoldReleaseMandateView>.Success(View(prior))
                : Refuse<HoldReleaseMandateView>("This mandate belongs to another immutable request.", HoldMandateErrorCodes.ImmutableConflict);
        var authority = await authorities.BindConsentAsync(credential, [AzoaScopes.TransferSign], ct);
        if (authority.IsError || authority.Result is null)
            return Refuse<HoldReleaseMandateView>(authority.Message, HoldMandateErrorCodes.AuthorityMissing);
        if (await mandates.GetOfferAsync(acceptance.OfferId, ct) is { } pending
            && pending.ActorUserId == credential.ActorUserId.ToString("N") && pending.TenantId == credential.TenantId?.ToString("N")
            && await holds.GetHoldAsync(pending.HoldRecordId, ct) is { } pendingHold)
            await SettleHoldPointerAsync(pendingHold, ct);
        var saved = await mandates.AdmitAsync(acceptance, authority.Result, ct);
        return saved is null ? await ExplainAdmissionRefusalAsync(acceptance, credential, ct)
            : AZOAResult<HoldReleaseMandateView>.Success(View(saved));
    }

    /// <summary>Names why an admission was refused by re-reading the offer and liability; see Services/Hold/AGENTS.md §mandate-codes.</summary>
    private async Task<AZOAResult<HoldReleaseMandateView>> ExplainAdmissionRefusalAsync(HoldReleaseMandateAcceptance acceptance,
        SigningCredentialWitness credential, CancellationToken ct)
    {
        var offer = await mandates.GetOfferAsync(acceptance.OfferId, ct);
        if (offer is null || offer.ActorUserId != credential.ActorUserId.ToString("N") || offer.TenantId != credential.TenantId?.ToString("N"))
            return Refuse<HoldReleaseMandateView>("The original disclosure was not found.", AzoaErrorCodes.NotFound);
        if (offer.RequestHash != acceptance.RequestHash)
            return Refuse<HoldReleaseMandateView>("The disclosure hash does not match the saved offer.", HoldMandateErrorCodes.TermsChanged);
        var request = JsonSerializer.Deserialize<HoldReleaseMandateRequest>(offer.RequestJson)!;
        var now = DateTimeOffset.UtcNow;
        if (request.Terms.ExpiresAt <= now)
            return Refuse<HoldReleaseMandateView>("The mandate's own expiry has passed.", HoldMandateErrorCodes.MandateExpired);
        if (request.Quote.ExpiresAt <= now)
            return Refuse<HoldReleaseMandateView>("The disclosed cost quote expired; offer again.", HoldMandateErrorCodes.QuoteExpired);
        var hold = await holds.GetHoldAsync(request.Terms.HoldRecordId, ct);
        if (hold is null) return Refuse<HoldReleaseMandateView>("The custody liability was not found.", AzoaErrorCodes.NotFound);
        if (ClassifyHold(hold, request.HoldVersion) is { } held) return Refuse<HoldReleaseMandateView>(held.Message, held.Code);
        return Refuse<HoldReleaseMandateView>("The exact mandate disclosure or current owner authority changed.", HoldMandateErrorCodes.TermsChanged);
    }

    /// <summary>Applies a due expiry to the mandate a hold points at, so an expired mandate cannot block a fresh offer; see §mandate-expiry.</summary>
    private async Task<bool> SettleHoldPointerAsync(HoldLedger hold, CancellationToken ct)
    {
        if (hold.ActiveReleaseMandateId is not { } pointer || await mandates.GetAsync(pointer, ct) is not { } row) return false;
        return (await SettleExpiryAsync(row, ct)).Status == "Expired";
    }

    /// <summary>Returns the mandate as it stands once any due expiry is persisted (Expired is also what a read reports).</summary>
    internal async Task<HoldReleaseMandate> SettleExpiryAsync(HoldReleaseMandate row, CancellationToken ct)
    {
        if (row.Status != "Active" || row.OperationId is not null || row.ExpiresAt > DateTimeOffset.UtcNow) return row;
        try
        {
            await mandates.ExpireAsync(row, DateTimeOffset.UtcNow, ct);
            return await mandates.GetAsync(row.Id, ct) ?? row;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger?.LogError(exception, "Lazy expiry of release mandate {MandateId} failed; returning it as read.", row.Id);
            return row;
        }
    }

    /// <summary>Why the hold cannot take a mandate now; null when its state, pointers and version are as offered.</summary>
    private static (string Message, string Code)? ClassifyHold(HoldLedger hold, long version)
    {
        if (hold.State != "Held") return ("The hold is not in a releasable state.", HoldMandateErrorCodes.HoldNotReleasable);
        if (hold.ActiveCommandId is not null || hold.ActiveReleaseMandateId is not null)
            return ("Another command or mandate is active on this hold.", HoldMandateErrorCodes.HoldBusy);
        if (hold.Version != version) return ("The hold changed since it was read.", HoldMandateErrorCodes.TermsChanged);
        return null;
    }

    private static AZOAResult<T> RefuseTerms<T>(HoldLedger hold, HoldReleaseMandateRequest request)
    {
        var terms = request.Terms;
        if (hold.ReleaseNotBefore is { } cutoff && terms.NotBefore < cutoff)
            return Refuse<T>("The mandate may not start before the hold window opens.", HoldMandateErrorCodes.WindowNotOpen);
        if (terms.NotBefore >= terms.ExpiresAt || terms.ExpiresAt <= DateTimeOffset.UtcNow)
            return Refuse<T>("The mandate's own expiry must be in the future and after its start.", HoldMandateErrorCodes.MandateExpired);
        if (request.Quote.TransferCosts is not null && terms.MaximumCosts is not null
            && !HoldReleaseMandateIdentity.CostsWithin(request.Quote, terms.MaximumCosts))
            return Refuse<T>("Current custody costs exceed the stated maximum costs.", HoldMandateErrorCodes.CostsExceedMaximum);
        return Refuse<T>("The terms do not match the stored hold.", HoldMandateErrorCodes.TermsChanged);
    }

    /// <summary>The recipient witness must be the beneficiary's own wallet row, not merely name the beneficiary.</summary>
    private async Task<bool> RecipientWalletBelongsAsync(SigningWalletWitness recipient, CancellationToken ct)
    {
        var wallet = await wallets.GetByIdAsync(recipient.Id, ct);
        return !wallet.IsError && wallet.Result is { } row && row.UserId == recipient.OwnerUserId
            && row.Address == recipient.Address && row.ChainType == recipient.ChainType;
    }

    private static AZOAResult<T> Refuse<T>(string message, string code) => AZOAResult<T>.FailureWithCode(message, code);
}

/// <summary>Stable wire codes for mandate offer/accept refusals; see Services/Hold/AGENTS.md §mandate-codes.</summary>
public static class HoldMandateErrorCodes
{
    public const string InvalidRequest = AzoaErrorCodes.InvalidRequest;
    public const string TermsChanged = "TERMS_CHANGED";
    public const string HoldBusy = "HOLD_BUSY";
    public const string HoldNotReleasable = "HOLD_NOT_RELEASABLE";
    public const string QuoteUnavailable = "QUOTE_UNAVAILABLE";
    public const string QuoteExpired = "QUOTE_EXPIRED";
    public const string AuthorityMissing = "AUTHORITY_MISSING";
    public const string ImmutableConflict = "IMMUTABLE_CONFLICT";
    public const string WindowNotOpen = "WINDOW_NOT_OPEN";
    public const string MandateExpired = "MANDATE_EXPIRED";
    public const string CostsExceedMaximum = "COSTS_EXCEED_MAXIMUM";
    public const string RecipientMismatch = "RECIPIENT_MISMATCH";

    /// <summary>HTTP status for a code: conflicts 409, an unavailable quote 503, everything else 400.</summary>
    public static int Status(string? code) => code switch
    {
        TermsChanged or HoldBusy or ImmutableConflict => StatusCodes.Status409Conflict,
        QuoteUnavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    };
}
