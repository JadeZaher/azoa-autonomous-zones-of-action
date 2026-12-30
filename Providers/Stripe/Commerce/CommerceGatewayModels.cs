// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Providers.Stripe.Commerce;

/// <summary>One line item on a commerce Checkout Session.</summary>
public sealed record CommerceCheckoutLineItem(string Name, long UnitAmountMinor, long Quantity, string Currency);

/// <summary>Request to create a commerce Checkout Session (always <c>mode=payment</c>, <c>azoa_rail=goods</c>).</summary>
public sealed record CommerceCheckoutSessionRequest(
    string SubProductId,
    string OrderId,
    string ClaimId,
    string Currency,
    IReadOnlyList<CommerceCheckoutLineItem> LineItems,
    string SuccessUrl,
    string CancelUrl,
    string ClientReferenceId,
    string TransferGroup,
    string? StatementDescriptorSuffix,
    string? CustomerEmail,
    DateTimeOffset? ExpiresAt,
    string IdempotencyKey,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Server-fetched Checkout Session facts for the commerce rail.</summary>
public sealed record CommerceCheckoutSessionResult(
    string Id,
    string? Url,
    string? PaymentIntentId,
    string Status,
    string PaymentStatus,
    long? AmountTotalMinor,
    string? Currency,
    string? CustomerEmail,
    bool Livemode,
    string? ClientReferenceId,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Server-fetched PaymentIntent facts for the commerce rail.</summary>
public sealed record CommercePaymentIntentResult(
    string Id,
    long AmountMinor,
    long AmountReceivedMinor,
    string Currency,
    string Status,
    string? LatestChargeId,
    string? TransferGroup,
    bool? Livemode,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Request to refund part or all of a commerce PaymentIntent.</summary>
public sealed record CommerceRefundRequest(
    string PaymentIntentId,
    long AmountMinor,
    string OrderId,
    string RefundId,
    string IdempotencyKey,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Server-fetched refund facts for the commerce rail.</summary>
public sealed record CommerceRefundResult(
    string Id,
    string PaymentIntentId,
    long AmountMinor,
    string Currency,
    string Status,
    bool? Livemode,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>One page of refunds for a PaymentIntent; <see cref="HasMore"/> false is complete evidence.</summary>
public sealed record CommerceRefundList(IReadOnlyList<CommerceRefundResult> Refunds, bool HasMore);

/// <summary>One currency entry of a Stripe balance.</summary>
public sealed record CommerceBalanceEntry(string Currency, long AmountMinor);

/// <summary>Platform available and pending balances returned by <c>GET /v1/balance</c>.</summary>
public sealed record CommerceStripeBalance(
    IReadOnlyList<CommerceBalanceEntry> Available,
    IReadOnlyList<CommerceBalanceEntry> Pending,
    bool Livemode);

/// <summary>Full account diagnostics returned by <c>GET /v1/account</c> or <c>GET /v1/accounts/{id}</c>.</summary>
public sealed record CommercePlatformAccountDiagnostics(
    string Id,
    string? Country,
    bool ChargesEnabled,
    bool PayoutsEnabled,
    bool DetailsSubmitted,
    IReadOnlyDictionary<string, string> Capabilities,
    string? ControllerType,
    string? DisabledReason,
    IReadOnlyList<string> CurrentlyDue,
    bool? Livemode)
{
    public bool TransfersActive =>
        Capabilities.TryGetValue("transfers", out var status)
        && string.Equals(status, "active", StringComparison.Ordinal);

    public bool ReadyForFunding => TransfersActive && PayoutsEnabled;
}
