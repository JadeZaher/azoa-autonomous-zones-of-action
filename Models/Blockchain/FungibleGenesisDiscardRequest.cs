namespace AZOA.WebAPI.Models.Blockchain;

/// <summary>Operator request to discard a platform genesis claim that never reached the chain.</summary>
public sealed record FungibleGenesisDiscardRequest(long Version, string Reason, bool ConfirmDiscard);

/// <summary>Stable codes of the unsent-genesis discard path.</summary>
public static class GenesisDiscardCodes
{
    public const string NotDiscardable = "GENESIS_NOT_DISCARDABLE";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const int MinReasonLength = 20;
    public const int MaxReasonLength = 500;
}
