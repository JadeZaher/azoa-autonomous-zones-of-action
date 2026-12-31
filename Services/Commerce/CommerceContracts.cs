// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Stripe.Commerce;

namespace AZOA.WebAPI.Services.Commerce;

/// <summary>A webhook event verified by signature and re-fetched server-side before dispatching to sinks.</summary>
public sealed record VerifiedCommerceWebhookEvent(
    string EventId,
    string EventType,
    string Environment,
    string StripeAccountId,
    bool Livemode,
    string? PaymentIntentId,
    string? CheckoutSessionId,
    string? ConnectedAccountId,
    string? ChargeId,
    string? RefundId,
    string? TransferId,
    string? ObjectId,
    IReadOnlyDictionary<string, string> Hints,
    CommerceCheckoutSessionResult? CheckoutSession,
    CommercePaymentIntentResult? PaymentIntent,
    CommercePlatformAccountDiagnostics? AccountDiagnostics,
    DateTimeOffset ReceivedAt,
    string PlatformAccountId = "",
    string? SubscriptionId = null,
    string? InvoiceId = null,
    string? DisputeId = null,
    string? ObjectStatus = null,
    long? ObjectAmountMinor = null,
    string? ObjectReason = null,
    string? TransferGroup = null);

/// <summary>Outcome returned by an <see cref="ICommerceWebhookEventSink"/>.</summary>
public sealed record CommerceWebhookHandleResult(bool Handled, bool Retryable = false, string? Message = null)
{
    public static CommerceWebhookHandleResult Ok { get; } = new(true);

    public static CommerceWebhookHandleResult Ignored { get; } = new(false);

    public static CommerceWebhookHandleResult Retry(string message) => new(false, true, message);
}

/// <summary>Downstream consumer of verified commerce webhook events.</summary>
public interface ICommerceWebhookEventSink
{
    bool Handles(string eventType);

    Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct);
}

/// <summary>Eligibility and readiness snapshot for a commerce payee.</summary>
public sealed record CommercePayeeEligibility(bool Eligible, string Status, string Reason, bool ReadyToReceive);

/// <summary>Read seam for payout and readiness decisions against a commerce payee.</summary>
public interface ICommercePayeeEligibilityReader
{
    Task<CommercePayeeEligibility> IsEligibleForPayoutAsync(string payeeId, CancellationToken ct);

    Task<CommercePayeeEligibility> EvaluateReadinessAsync(string payeeId, bool refreshFromStripe, CancellationToken ct);
}

/// <summary>Outbound partner callback event dispatched for commerce lifecycle updates.</summary>
public sealed record CommercePartnerCallbackEvent(
    string SubProductId,
    string Environment,
    string EventType,
    string IdempotencyId,
    object Data);

/// <summary>Dispatches verified commerce lifecycle events to a sub-product partner endpoint.</summary>
public interface ICommercePartnerCallbackDispatcher
{
    Task DispatchAsync(CommercePartnerCallbackEvent evt, CancellationToken ct = default);
}
