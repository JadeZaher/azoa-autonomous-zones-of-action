namespace AZOA.WebAPI.Models.Blockchain;

/// <summary>One-call genesis consent: fresh authority, fresh quote and acceptance bounded by the operator's displayed caps.</summary>
public sealed record FungibleAuthorizeAcceptRequest(long Version, Guid RequestId, string MaxNetworkFeeBaseUnits,
    string MaxMinimumBalanceBaseUnits, string ExpectedPayerAddress);

/// <summary>Stable refusal codes of the one-call authorize-and-accept path.</summary>
public static class FungibleAuthorizeAcceptCodes
{
    public const string StaleOperatorSession = "STALE_OPERATOR_SESSION";
    public const string QuoteOverCap = "QUOTE_OVER_CAP";
    public const string PayerMismatch = "PAYER_MISMATCH";
    public const string VersionChanged = "VERSION_CHANGED";
    public const string CurrencyMismatch = "QUOTE_CURRENCY_MISMATCH";
    public const string InvalidRequest = "INVALID_REQUEST";
}
