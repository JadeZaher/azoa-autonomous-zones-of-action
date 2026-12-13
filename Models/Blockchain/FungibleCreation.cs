using System.Text.Json.Serialization;
using AZOA.WebAPI.Core;

namespace AZOA.WebAPI.Models.Blockchain;

public sealed record FungibleCreationIntent(string PreparationKey, int Generation, Guid ActorUserId,
    Guid? TenantId, string ChainType, ChainNetwork Network, string CreatorAddress, SigningContext SigningContext,
    string Name, string UnitName, string TotalBaseUnits, int Decimals, bool DefaultFrozen,
    string ManagerAddress, string ReserveAddress, string FreezeAddress, string ClawbackAddress,
    string? Url = null, string? MetadataHashBase64 = null, FungibleCreationQuote? Quote = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReplayKeyHex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MaxNetworkFeeBaseUnits = null);

/// <summary>Chain-neutral dry run of a creation: outcome, native cost, validity bound and the exact asset fields.</summary>
public sealed record FungibleCreationPreview(bool WouldSucceed, string? FailureMessage, string NetworkFeeBaseUnits,
    string ReservedBalanceBaseUnits, string NativeCurrency, int NativeDecimals, string ValidFromPosition,
    string ValidUntilPosition, DateTimeOffset? ApproximateValidUntilUtc, FungibleCreationAssetFields Asset);

public sealed record FungibleCreationAssetFields(string Name, string UnitName, string TotalBaseUnits, int Decimals,
    bool DefaultFrozen, string ManagerAddress, string ReserveAddress, string FreezeAddress, string ClawbackAddress, string? ReplayKeyHex);

public sealed record FungibleCreationQuote(string QuoteId, string IntentHash, string ProtocolIdentity,
    string NetworkFeeBaseUnits, string MinimumBalanceBaseUnits, string Currency, int Decimals,
    string PayerAddress, DateTimeOffset ExpiresAt);

/// <summary>Signed creation candidate; ValidUntilPosition is the provider's last chain position the bytes can land (Algorand LastValid), null on legacy rows.</summary>
public sealed record PreparedFungibleCreation(string PreparationId, string TransactionId,
    string SignedTransactionBase64, string ProtocolIdentity, FungibleCreationIntent Intent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ValidUntilPosition = null);

public sealed record FungibleCreationObservation(string Verdict, string TransactionId,
    string ProtocolIdentity, string? AssetId = null, string? ConfirmedRound = null, string? EvidenceJson = null);

public sealed record FungibleCreationGeneration(int Generation, string IntentJson, string PreparedJson,
    string ObservationJson, string? AuthorityId, string? AuthorityJson);
