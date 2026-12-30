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

/// <summary>Request to create a commerce Stripe Customer.</summary>
public sealed record CommerceCustomerRequest(
    string Email,
    string? Name,
    string SubProductId,
    string ExternalCustomerId,
    string IdempotencyKey,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Server-fetched Stripe Customer facts for the commerce rail.</summary>
public sealed record CommerceCustomerResult(
    string Id,
    string? Email,
    string? Name,
    bool Livemode,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Request to create a commerce subscription Checkout Session (<c>mode=subscription</c>, <c>azoa_rail=goods</c>).</summary>
public sealed record CommerceSubscriptionCheckoutSessionRequest(
    string SubProductId,
    string SubscriptionIntentId,
    string ExternalReferenceId,
    string StripeCustomerId,
    string ProductName,
    long UnitAmountMinor,
    string Currency,
    string SuccessUrl,
    string CancelUrl,
    string? ConnectedAccountId,
    int? ApplicationFeeBps,
    string IdempotencyKey,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Server-fetched subscription Checkout Session facts for the commerce rail.</summary>
public sealed record CommerceSubscriptionCheckoutSessionResult(
    string Id,
    string? Url,
    string? CustomerId,
    string? SubscriptionId,
    string Status,
    string PaymentStatus,
    bool Livemode,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>One subscription item on a Stripe Subscription.</summary>
public sealed record CommerceSubscriptionItemResult(
    string Id,
    string? PriceId,
    string? ProductId);

/// <summary>Server-fetched Stripe Subscription facts for the commerce rail.</summary>
public sealed record CommerceSubscriptionResult(
    string Id,
    string Status,
    bool CancelAtPeriodEnd,
    DateTimeOffset? CurrentPeriodEnd,
    IReadOnlyList<CommerceSubscriptionItemResult> Items,
    bool Livemode,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Request to cancel a Stripe Subscription immediately or at period end.</summary>
public sealed record CommerceCancelSubscriptionRequest(
    string SubscriptionId,
    bool AtPeriodEnd);

/// <summary>Request to create a monthly recurring Stripe Price for a subscription price change.</summary>
public sealed record CommerceCreateRecurringPriceRequest(
    string ProductName,
    long UnitAmountMinor,
    string Currency,
    string SubProductId);

/// <summary>Server-fetched Stripe Price facts for the commerce rail.</summary>
public sealed record CommercePriceResult(
    string Id,
    string? ProductId,
    long UnitAmountMinor,
    string Currency,
    bool Livemode);

/// <summary>Request to update a Stripe Subscription item to a new price.</summary>
public sealed record CommerceUpdateSubscriptionPriceRequest(
    string SubscriptionId,
    string SubscriptionItemId,
    string NewPriceId,
    string ProrationBehavior);

/// <summary>Request to create a Stripe Billing Portal session.</summary>
public sealed record CommerceBillingPortalSessionRequest(
    string StripeCustomerId,
    string ReturnUrl);

/// <summary>Server-fetched Stripe Billing Portal session facts.</summary>
public sealed record CommerceBillingPortalSessionResult(
    string Id,
    string Url,
    bool Livemode);

/// <summary>Request to create a manual-capture PaymentIntent hold (<c>capture_method=manual</c>).</summary>
public sealed record CommerceCreateHoldPaymentIntentRequest(
    string SubProductId,
    string ExternalReferenceId,
    long AmountMinor,
    string Currency,
    string CustomerEmail,
    string? StripeCustomerId,
    string? ConnectedAccountId,
    long? ApplicationFeeAmountMinor,
    string? Description,
    string IdempotencyKey,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>Server-fetched manual-capture PaymentIntent hold facts.</summary>
public sealed record CommerceHoldPaymentIntentResult(
    string Id,
    string? ClientSecret,
    long AmountMinor,
    long AmountCapturableMinor,
    long AmountReceivedMinor,
    string Currency,
    string Status,
    DateTimeOffset? CreatedAtUtc,
    bool Livemode,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Request to capture a manual-capture PaymentIntent hold.</summary>
public sealed record CommerceCapturePaymentIntentRequest(
    string PaymentIntentId,
    long? AmountToCaptureMinor,
    string IdempotencyKey);

/// <summary>Request to cancel/release a manual-capture PaymentIntent hold.</summary>
public sealed record CommerceCancelPaymentIntentRequest(
    string PaymentIntentId,
    string? CancellationReason,
    string IdempotencyKey);
