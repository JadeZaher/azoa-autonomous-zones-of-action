// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Notifications;
using SurrealForge.Client;

namespace AZOA.WebAPI.Services.Commerce.Disputes;

/// <summary>
/// Consumes verified <c>charge.dispute.*</c> webhook events: updates durable <c>commerce_hold</c> status via CAS,
/// projects the <c>CommerceEscrowHold</c> holon (non-fatal), dispatches signed partner callbacks, and raises critical
/// operator alerts on dispute creation or loss.
/// </summary>
/// <remarks>
/// The shipped <c>commerce_hold.status</c> SCHEMAFULL assertion does not include <c>"charged_back"</c>.
/// On a lost dispute the hold stays in <c>"disputed"</c> with <c>LastError = "charged_back"</c>, while the outbound
/// partner callback reports the exact Stripe dispute status (<c>"lost"</c>).
/// </remarks>
public sealed class CommerceDisputeWebhookSink(
    ICommerceMoneyStore store,
    ICommercePartnerCallbackDispatcher? callbackDispatcher = null,
    ICommerceHolonProjector? holonProjector = null,
    IOperatorAlertSink? operatorAlerts = null,
    TimeProvider? clock = null,
    ILogger<CommerceDisputeWebhookSink>? logger = null) : ICommerceWebhookEventSink
{
    public const string DisputeCreatedEvent = "charge.dispute.created";
    public const string DisputeUpdatedEvent = "charge.dispute.updated";
    public const string DisputeClosedEvent = "charge.dispute.closed";
    public const string DisputeFundsWithdrawnEvent = "charge.dispute.funds_withdrawn";
    public const string DisputeFundsReinstatedEvent = "charge.dispute.funds_reinstated";

    public const string CallbackCreatedType = "commerce.dispute.created";
    public const string CallbackUpdatedType = "commerce.dispute.updated";
    public const string CallbackClosedType = "commerce.dispute.closed";

    private static readonly HashSet<string> SupportedEvents = new(StringComparer.Ordinal)
    {
        DisputeCreatedEvent,
        DisputeUpdatedEvent,
        DisputeClosedEvent,
        DisputeFundsWithdrawnEvent,
        DisputeFundsReinstatedEvent,
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool Handles(string eventType) => SupportedEvents.Contains(eventType);

    public async Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (!Handles(evt.EventType))
            return CommerceWebhookHandleResult.Ignored;

        var hold = !string.IsNullOrWhiteSpace(evt.PaymentIntentId)
            ? await store.FindHoldByPaymentIntentAsync(evt.Environment, evt.StripeAccountId, evt.PaymentIntentId, ct)
            : null;

        CommerceOrder? order = null;
        string? checkoutSessionId = evt.CheckoutSessionId;
        if (!string.IsNullOrWhiteSpace(evt.PaymentIntentId))
        {
            var payment = await store.FindPaymentByIntentAsync(evt.Environment, evt.StripeAccountId, evt.PaymentIntentId, ct);
            if (payment is not null)
            {
                order = await store.GetOrderAsync(payment.OrderId, ct);
                if (order is not null && string.IsNullOrWhiteSpace(checkoutSessionId))
                {
                    var claim = await store.GetClaimByOrderAsync(order.Id, ct);
                    checkoutSessionId = claim?.StripeCheckoutSessionId;
                }
            }
        }

        if (hold is null && order is null)
            return CommerceWebhookHandleResult.Ignored;

        var subProductId = hold?.SubProductId ?? order!.SubProductId;
        var environment = hold?.Environment ?? order!.Environment;
        var disputeStatus = evt.ObjectStatus?.Trim().ToLowerInvariant();
        var now = _clock.GetUtcNow();

        if (hold is not null)
        {
            var updatedHold = CloneHold(hold, now);
            var changed = false;

            if (string.Equals(evt.EventType, DisputeFundsReinstatedEvent, StringComparison.Ordinal))
            {
                if (!string.Equals(updatedHold.Status, "captured", StringComparison.Ordinal))
                {
                    updatedHold.Status = "captured";
                    updatedHold.LastError = null;
                    changed = true;
                }
            }
            else if (string.Equals(evt.EventType, DisputeClosedEvent, StringComparison.Ordinal))
            {
                if (disputeStatus is "won" or "warning_closed")
                {
                    updatedHold.Status = "captured";
                    updatedHold.LastError = null;
                    changed = true;
                }
                else if (string.Equals(disputeStatus, "lost", StringComparison.Ordinal))
                {
                    updatedHold.Status = "disputed";
                    updatedHold.LastError = "charged_back";
                    changed = true;
                }
                else if (!string.Equals(updatedHold.Status, "disputed", StringComparison.Ordinal))
                {
                    updatedHold.Status = "disputed";
                    changed = true;
                }
            }
            else
            {
                if (!string.Equals(updatedHold.Status, "disputed", StringComparison.Ordinal))
                {
                    updatedHold.Status = "disputed";
                    changed = true;
                }
            }

            if (changed)
            {
                var updated = await store.TryUpdateHoldAsync(updatedHold, hold.Version, ct);
                if (!updated)
                    return CommerceWebhookHandleResult.Retry($"CAS conflict updating commerce_hold '{hold.Id}' for dispute event '{evt.EventId}'.");

                updatedHold.Version = hold.Version + 1;
                await TryProjectHoldAsync(updatedHold, ct);
            }
        }

        var callbackType = evt.EventType switch
        {
            DisputeCreatedEvent => CallbackCreatedType,
            DisputeClosedEvent => CallbackClosedType,
            _ => CallbackUpdatedType,
        };

        var canonicalOrderId = order is null
            ? null
            : CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, order.Id);
        var amountMinor = evt.ObjectAmountMinor ?? hold?.AmountMinor ?? order?.TotalMinor;

        if (callbackDispatcher is not null)
        {
            await callbackDispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
                subProductId,
                environment,
                callbackType,
                $"{callbackType}:{evt.EventId}",
                new
                {
                    disputeId = evt.DisputeId ?? evt.ObjectId,
                    paymentIntentId = evt.PaymentIntentId,
                    chargeId = evt.ChargeId ?? hold?.ChargeId,
                    holdId = hold?.Id,
                    orderId = canonicalOrderId,
                    orderRequestKey = order?.RequestKey,
                    checkoutSessionId,
                    status = evt.ObjectStatus ?? (string.Equals(evt.EventType, DisputeFundsReinstatedEvent, StringComparison.Ordinal) ? "funds_reinstated" : "disputed"),
                    amountMinor,
                    reason = evt.ObjectReason,
                }), ct);
        }

        var isLost = string.Equals(evt.EventType, DisputeClosedEvent, StringComparison.Ordinal)
                     && string.Equals(disputeStatus, "lost", StringComparison.Ordinal);
        if (operatorAlerts is not null
            && (string.Equals(evt.EventType, DisputeCreatedEvent, StringComparison.Ordinal) || isLost))
        {
            var disputeRef = evt.DisputeId ?? evt.ObjectId ?? evt.EventId;
            await operatorAlerts.SendAsync(new OperatorAlert(
                Key: $"commerce-dispute:{subProductId}:{disputeRef}",
                Severity: "critical",
                Title: isLost ? "Commerce dispute lost" : "Commerce dispute opened",
                Summary: $"Dispute '{disputeRef}' ({disputeStatus ?? evt.EventType}) in sub-product '{subProductId}' ({environment}). Hold: '{hold?.Id ?? "none"}', reason: '{evt.ObjectReason ?? "unspecified"}'."), ct);
        }

        return CommerceWebhookHandleResult.Ok;
    }

    private async Task TryProjectHoldAsync(CommerceHold hold, CancellationToken ct)
    {
        if (holonProjector is null)
            return;

        try
        {
            await holonProjector.ProjectEscrowHoldAsync(new CommerceEscrowHoldProjection(
                BrokerId: hold.BrokerId,
                SubProductId: hold.SubProductId,
                Environment: hold.Environment,
                HoldId: hold.Id,
                PaymentIntentId: hold.PaymentIntentId,
                ExternalReferenceId: hold.ExternalReferenceId,
                AmountMinor: hold.AmountMinor,
                Currency: hold.Currency,
                Status: hold.Status,
                PayeeId: hold.PayeeId,
                CapturedMinor: hold.CapturedMinor,
                RefundedMinor: hold.RefundedMinor,
                TransferredMinor: hold.TransferredMinor), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            logger?.LogWarning("Failed to project CommerceEscrowHold holon for disputed hold {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (SurrealStatementException ex)
        {
            logger?.LogWarning("Failed to project CommerceEscrowHold holon for disputed hold {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (TimeoutException ex)
        {
            logger?.LogWarning("Timed out projecting CommerceEscrowHold holon for disputed hold {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            logger?.LogWarning("Network failure projecting CommerceEscrowHold holon for disputed hold {HoldId}: {Message}", hold.Id, ex.Message);
        }
    }

    private static CommerceHold CloneHold(CommerceHold source, DateTimeOffset now) => new()
    {
        Id = source.Id,
        BrokerId = source.BrokerId,
        SubProductId = source.SubProductId,
        Environment = source.Environment,
        BindingId = source.BindingId,
        StripeAccountId = source.StripeAccountId,
        ExternalReferenceId = source.ExternalReferenceId,
        PaymentIntentId = source.PaymentIntentId,
        ChargeId = source.ChargeId,
        CustomerId = source.CustomerId,
        AmountMinor = source.AmountMinor,
        CapturedMinor = source.CapturedMinor,
        RefundedMinor = source.RefundedMinor,
        TransferredMinor = source.TransferredMinor,
        Currency = source.Currency,
        Status = source.Status,
        PayeeId = source.PayeeId,
        HolonId = source.HolonId,
        TransferGroup = source.TransferGroup,
        LastError = source.LastError,
        Version = source.Version,
        CreatedAt = source.CreatedAt,
        UpdatedAt = now,
        ExpiresAt = source.ExpiresAt,
    };
}
