// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

namespace AZOA.WebAPI.Services.Commerce.Webhooks;

/// <summary>Durable states of a commerce webhook inbox row (mirrors <see cref="CommerceWebhookEvent.Status"/>).</summary>
public static class CommerceWebhookStatuses
{
    public const string Received = "received";
    public const string Processed = "processed";
    public const string IgnoredWrongMode = "ignored_wrong_mode";
    public const string QuarantinedForeign = "quarantined_foreign";
    public const string Failed = "failed";

    public static bool IsValid(string? status) => status is Received or Processed or IgnoredWrongMode or QuarantinedForeign or Failed;

    public static bool IsTerminal(string? status) => status is Processed or IgnoredWrongMode or QuarantinedForeign;
}

/// <summary>Result of admitting a commerce webhook event into the inbox.</summary>
public sealed record CommerceWebhookAdmission(CommerceWebhookEvent Event, bool Admitted);

/// <summary>Persistence seam for the commerce webhook inbox and own-row Checkout Session ownership checks.</summary>
public interface ICommerceWebhookStore
{
    /// <summary>
    /// Idempotently inserts <paramref name="candidate"/> keyed on <c>(environment, stripe_account_id, stripe_event_id)</c>.
    /// When a row already exists, returns it with <see cref="CommerceWebhookAdmission.Admitted"/> set to <c>false</c>.
    /// </summary>
    Task<AZOAResult<CommerceWebhookAdmission>> AdmitAsync(CommerceWebhookEvent candidate, CancellationToken ct = default);

    /// <summary>Transitions a non-terminal inbox row to <paramref name="status"/> using optimistic concurrency.</summary>
    Task<AZOAResult<CommerceWebhookEvent>> UpdateStatusAsync(string recordId, string status, CancellationToken ct = default);

    /// <summary>
    /// True when commerce holds a <c>commerce_payment_claim</c> or <c>commerce_payment</c> row matching
    /// <paramref name="checkoutSessionId"/> or <paramref name="paymentIntentId"/> in <paramref name="environment"/> on
    /// <paramref name="stripeAccountId"/>. A read error is an error result, never <c>false</c>.
    /// </summary>
    Task<AZOAResult<bool>> OwnsCheckoutSessionAsync(
        string environment, string stripeAccountId, string checkoutSessionId, string? paymentIntentId, CancellationToken ct = default);
}
