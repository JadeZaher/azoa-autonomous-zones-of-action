// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Holons;
using SurrealForge.Client;

namespace AZOA.WebAPI.Services.Commerce.Subscriptions;

/// <summary>
/// Consumes verified <c>customer.subscription.*</c> and <c>invoice.*</c> webhook events: updates durable
/// <c>commerce_subscription</c> status via CAS, projects the <c>CommerceSubscription</c> holon (non-fatal),
/// and dispatches signed partner callbacks.
/// </summary>
public sealed class CommerceSubscriptionWebhookSink(
    ICommerceMoneyStore store,
    ICommercePartnerCallbackDispatcher? callbackDispatcher = null,
    ICommerceHolonProjector? holonProjector = null,
    TimeProvider? clock = null,
    ILogger<CommerceSubscriptionWebhookSink>? logger = null) : ICommerceWebhookEventSink
{
    public const string SubscriptionCreatedEvent = "customer.subscription.created";
    public const string SubscriptionUpdatedEvent = "customer.subscription.updated";
    public const string SubscriptionDeletedEvent = "customer.subscription.deleted";
    public const string InvoicePaidEvent = "invoice.paid";
    public const string InvoicePaymentFailedEvent = "invoice.payment_failed";

    public const string CallbackUpdatedType = "commerce.subscription.updated";
    public const string CallbackCanceledType = "commerce.subscription.canceled";
    public const string CallbackInvoicePaidType = "commerce.invoice.paid";
    public const string CallbackInvoicePaymentFailedType = "commerce.invoice.payment_failed";

    private static readonly HashSet<string> SupportedEvents = new(StringComparer.Ordinal)
    {
        SubscriptionCreatedEvent,
        SubscriptionUpdatedEvent,
        SubscriptionDeletedEvent,
        InvoicePaidEvent,
        InvoicePaymentFailedEvent,
    };

    private static readonly HashSet<string> ValidStatuses = new(StringComparer.Ordinal)
    {
        "pending",
        "incomplete",
        "incomplete_expired",
        "trialing",
        "active",
        "past_due",
        "canceled",
        "unpaid",
        "paused",
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool Handles(string eventType) => SupportedEvents.Contains(eventType);

    public async Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (!Handles(evt.EventType))
            return CommerceWebhookHandleResult.Ignored;

        CommerceSubscription? sub = null;
        if (!string.IsNullOrWhiteSpace(evt.SubscriptionId))
            sub = await store.FindSubscriptionByStripeIdAsync(evt.Environment, evt.StripeAccountId, evt.SubscriptionId, ct);

        if (sub is null && !string.IsNullOrWhiteSpace(evt.CheckoutSessionId))
            sub = await store.FindSubscriptionByCheckoutSessionAsync(evt.Environment, evt.StripeAccountId, evt.CheckoutSessionId, ct);

        if (sub is null)
            return CommerceWebhookHandleResult.Ignored;

        var now = _clock.GetUtcNow();
        var nextStatus = ResolveNextStatus(evt, sub.Status);
        var backfilledStripeId = string.IsNullOrWhiteSpace(sub.StripeSubscriptionId) && !string.IsNullOrWhiteSpace(evt.SubscriptionId)
            ? evt.SubscriptionId
            : sub.StripeSubscriptionId;

        var needsUpdate = !string.Equals(nextStatus, sub.Status, StringComparison.Ordinal)
                          || !string.Equals(backfilledStripeId, sub.StripeSubscriptionId, StringComparison.Ordinal);

        var current = sub;
        if (needsUpdate)
        {
            var updatedSub = CloneSubscription(sub, now);
            updatedSub.Status = nextStatus;
            updatedSub.StripeSubscriptionId = backfilledStripeId;
            if (string.Equals(evt.EventType, InvoicePaymentFailedEvent, StringComparison.Ordinal))
                updatedSub.LastError = "invoice_payment_failed";
            else if (string.Equals(evt.EventType, InvoicePaidEvent, StringComparison.Ordinal) || string.Equals(nextStatus, "active", StringComparison.Ordinal))
                updatedSub.LastError = null;

            var ok = await store.TryUpdateSubscriptionAsync(updatedSub, sub.Version, ct);
            if (!ok)
                return CommerceWebhookHandleResult.Retry($"CAS conflict updating commerce_subscription '{sub.Id}' for event '{evt.EventId}'.");

            updatedSub.Version = sub.Version + 1;
            current = updatedSub;
            await TryProjectSubscriptionAsync(updatedSub, ct);
        }

        if (callbackDispatcher is not null)
        {
            var callbackType = evt.EventType switch
            {
                SubscriptionDeletedEvent => CallbackCanceledType,
                InvoicePaidEvent => CallbackInvoicePaidType,
                InvoicePaymentFailedEvent => CallbackInvoicePaymentFailedType,
                _ => CallbackUpdatedType,
            };

            await callbackDispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
                current.SubProductId,
                current.Environment,
                callbackType,
                $"{callbackType}:{evt.EventId}",
                new
                {
                    subscriptionId = current.Id,
                    stripeSubscriptionId = current.StripeSubscriptionId ?? evt.SubscriptionId,
                    invoiceId = evt.InvoiceId,
                    externalReferenceId = current.ExternalReferenceId,
                    status = current.Status,
                    amountMinor = evt.ObjectAmountMinor ?? current.AmountMinor,
                }), ct);
        }

        return CommerceWebhookHandleResult.Ok;
    }

    private static string ResolveNextStatus(VerifiedCommerceWebhookEvent evt, string currentStatus)
    {
        if (string.Equals(evt.EventType, SubscriptionDeletedEvent, StringComparison.Ordinal))
            return "canceled";

        if (string.Equals(evt.EventType, InvoicePaymentFailedEvent, StringComparison.Ordinal))
            return currentStatus is "canceled" or "unpaid" ? currentStatus : "past_due";

        if (string.Equals(evt.EventType, InvoicePaidEvent, StringComparison.Ordinal))
            return currentStatus is "pending" or "incomplete" or "past_due" or "unpaid" ? "active" : currentStatus;

        var candidate = evt.ObjectStatus?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(candidate) && ValidStatuses.Contains(candidate))
            return candidate;

        return currentStatus;
    }

    private async Task TryProjectSubscriptionAsync(CommerceSubscription sub, CancellationToken ct)
    {
        if (holonProjector is null)
            return;

        try
        {
            await holonProjector.ProjectSubscriptionAsync(new CommerceSubscriptionProjection(
                BrokerId: sub.BrokerId,
                SubProductId: sub.SubProductId,
                Environment: sub.Environment,
                SubscriptionId: sub.Id,
                ExternalReferenceId: sub.ExternalReferenceId,
                AmountMinor: sub.AmountMinor,
                Currency: sub.Currency,
                Status: sub.Status,
                StripeSubscriptionId: sub.StripeSubscriptionId,
                StripeCheckoutSessionId: sub.StripeCheckoutSessionId,
                PayeeId: sub.PayeeId,
                CancelAtPeriodEnd: sub.CancelAtPeriodEnd), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            logger?.LogWarning("Failed to project CommerceSubscription holon for {SubscriptionId}: {Message}", sub.Id, ex.Message);
        }
        catch (SurrealStatementException ex)
        {
            logger?.LogWarning("Failed to project CommerceSubscription holon for {SubscriptionId}: {Message}", sub.Id, ex.Message);
        }
        catch (TimeoutException ex)
        {
            logger?.LogWarning("Timed out projecting CommerceSubscription holon for {SubscriptionId}: {Message}", sub.Id, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            logger?.LogWarning("Network failure projecting CommerceSubscription holon for {SubscriptionId}: {Message}", sub.Id, ex.Message);
        }
    }

    private static CommerceSubscription CloneSubscription(CommerceSubscription source, DateTimeOffset now) => new()
    {
        Id = source.Id,
        BrokerId = source.BrokerId,
        SubProductId = source.SubProductId,
        Environment = source.Environment,
        BindingId = source.BindingId,
        StripeAccountId = source.StripeAccountId,
        ExternalReferenceId = source.ExternalReferenceId,
        StripeSubscriptionId = source.StripeSubscriptionId,
        StripeCheckoutSessionId = source.StripeCheckoutSessionId,
        StripeCustomerId = source.StripeCustomerId,
        PriceId = source.PriceId,
        Status = source.Status,
        AmountMinor = source.AmountMinor,
        Currency = source.Currency,
        PayeeId = source.PayeeId,
        CancelAtPeriodEnd = source.CancelAtPeriodEnd,
        CurrentPeriodEnd = source.CurrentPeriodEnd,
        HolonId = source.HolonId,
        LastError = source.LastError,
        Version = source.Version,
        CreatedAt = source.CreatedAt,
        UpdatedAt = now,
    };
}
