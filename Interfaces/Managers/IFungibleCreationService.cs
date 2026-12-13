using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Interfaces.Managers;

/// <summary>Admits explicitly authorized fungible creation and recovers its exact chain and local effects.</summary>
public interface IFungibleCreationService
{
    Task<AZOAResult<FungibleCreationQuote>> QuoteAsync(FungibleCreationIntent intent, CancellationToken ct = default);
    /// <summary>Accepts one immutable unexpired quote without signing or broadcasting.</summary>
    Task<AZOAResult<FungibleCreationView>> AdmitAsync(FungibleCreationCommand command, CancellationToken ct = default);
    /// <summary>Persists a current cost quote for the original participant without accepting it.</summary>
    Task<AZOAResult<FungibleCreationView>> OfferQuoteAsync(string id, Guid actor, Guid? tenant, CancellationToken ct = default);
    /// <summary>Accepts an exact displayed quote and version; signing remains a separate continuation.</summary>
    Task<AZOAResult<FungibleCreationView>> AcceptQuoteAsync(string id, Guid actor, Guid? tenant, long version, string quoteId, CancellationToken ct = default);
    /// <summary>Re-binds fresh authority, offers a fresh quote and accepts that exact quote within the caps in one call; never signs or broadcasts.</summary>
    Task<AZOAResult<FungibleCreationView>> AuthorizeAndAcceptAsync(string id, Guid actor, Guid? tenant,
        AZOA.WebAPI.Models.Signing.SigningCredentialWitness credential, FungibleAuthorizeAcceptRequest request, CancellationToken ct = default);
    /// <summary>Continues the participant's original operation with current readiness and signing authority.</summary>
    Task<AZOAResult<FungibleCreationView>> ContinueAsync(string id, Guid actor, Guid? tenant, CancellationToken ct = default,
        AZOA.WebAPI.Models.Signing.SigningCredentialWitness? credential = null, FungibleContinuationRequest? authorization = null);
    /// <summary>Observes, rebroadcasts authorized exact wire and projects confirmed evidence without fresh signatures.</summary>
    Task<AZOAResult<FungibleCreationView>> RefreshAsync(string id, Guid actor, Guid? tenant, CancellationToken ct = default);
    Task<AZOAResult<FungibleCreationView>> GetAsync(string id, Guid actor, Guid? tenant, CancellationToken ct = default);
    Task<IReadOnlyList<FungibleCreationView>> ListAsync(Guid actor, Guid? tenant, int offset, int limit, CancellationToken ct = default);
    Task<AZOAResult<FungibleCreationView>> CancelAsync(string id, FungibleContinuationRequest request,
        AZOA.WebAPI.Models.Signing.SigningCredentialWitness credential, CancellationToken ct = default);
    /// <summary>Dry-runs the frozen genesis intent on the bound provider (fields, fee, reserved balance, validity); writes nothing.</summary>
    Task<AZOAResult<FungibleCreationPreview>> PreviewGenesisAsync(string id, Guid actor, CancellationToken ct = default);
    /// <summary>Single irreversible genesis consent: replay-key dedupe, quote, prepare, submit, bounded wait and verify in one flow; a repeat with the same request resumes.</summary>
    Task<AZOAResult<FungibleCreationView>> ConfirmGenesisAsync(string id, FungibleGenesisConfirmRequest request,
        AZOA.WebAPI.Models.Signing.SigningCredentialWitness credential, CancellationToken ct = default);
    /// <summary>Discards a platform genesis claim that never reached the chain so a corrected definition can be claimed; refuses with GENESIS_NOT_DISCARDABLE otherwise.</summary>
    Task<AZOAResult<FungibleCreationView>> DiscardGenesisAsync(string id, FungibleGenesisDiscardRequest request,
        AZOA.WebAPI.Models.Signing.SigningCredentialWitness credential, CancellationToken ct = default);
    Task<AZOAResult<FungibleCreationView>> ReplaceAsync(string id, FungibleContinuationRequest request,
        AZOA.WebAPI.Models.Signing.SigningCredentialWitness credential, CancellationToken ct = default);
    Task<AZOAResult<FungibleAttachmentView>> GetAttachmentAsync(string id, Guid actor, Guid? tenant, CancellationToken ct = default);
    Task<AZOAResult<FungibleAttachmentView>> AttachAsync(string id, FungibleAttachmentRequest request,
        AZOA.WebAPI.Models.Signing.SigningCredentialWitness credential, CancellationToken ct = default);
}
