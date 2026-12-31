// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Notifications;
using SurrealForge.Client;

namespace AZOA.WebAPI.Services.Commerce.Refunds;

/// <summary>
/// Consumes verified external <c>charge.refunded</c> and <c>transfer.reversed</c> webhook events:
/// updates durable <c>commerce_hold</c> refund totals monotonically via CAS, projects <c>CommerceEscrowHold</c>
/// holons (non-fatal), dispatches signed partner callbacks, and alerts operators on reversed transfers.
/// </summary>
public sealed class CommerceExternalRefundWebhookSink(
    ICommerceMoneyStore store,
    ICommercePartnerCallbackDispatcher? callbackDispatcher = null,
    ICommerceHolonProjector? holonProjector = null,
    IOperatorAlertSink? operatorAlerts = null,
    TimeProvider? clock = null,
    ILogger<CommerceExternalRefundWebhookSink>? logger = null) : ICommerceWebhookEventSink
{
    public const string ChargeRefundedEvent = "charge.refunded";
    public const string TransferReversedEvent = "transfer.reversed";

    public const string CallbackOrderRefundedType = "commerce.order.refunded";
    public const string CallbackPayoutReversedType = "commerce.payout.reversed";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool Handles(string eventType) =>
        string.Equals(eventType, ChargeRefundedEvent, StringComparison.Ordinal)
        || string.Equals(eventType, TransferReversedEvent, StringComparison.Ordinal);

    public Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (string.Equals(evt.EventType, ChargeRefundedEvent, StringComparison.Ordinal))
            return HandleChargeRefundedAsync(evt, ct);
        if (string.Equals(evt.EventType, TransferReversedEvent, StringComparison.Ordinal))
            return HandleTransferReversedAsync(evt, ct);
        return Task.FromResult(CommerceWebhookHandleResult.Ignored);
    }

    private async Task<CommerceWebhookHandleResult> HandleChargeRefundedAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
    {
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
        var incomingAmount = Math.Max(0, evt.ObjectAmountMinor ?? 0);
        var updatedRefundedMinor = incomingAmount;

        if (hold is not null)
        {
            var baseCaptured = hold.CapturedMinor > 0 ? hold.CapturedMinor : hold.AmountMinor;
            updatedRefundedMinor = Math.Max(hold.RefundedMinor, incomingAmount);
            var nextStatus = baseCaptured > 0 && updatedRefundedMinor >= baseCaptured
                ? "refunded"
                : "partially_refunded";

            if (updatedRefundedMinor != hold.RefundedMinor || !string.Equals(nextStatus, hold.Status, StringComparison.Ordinal))
            {
                var updatedHold = CloneHold(hold, _clock.GetUtcNow());
                updatedHold.RefundedMinor = updatedRefundedMinor;
                updatedHold.Status = nextStatus;

                var ok = await store.TryUpdateHoldAsync(updatedHold, hold.Version, ct);
                if (!ok)
                    return CommerceWebhookHandleResult.Retry($"CAS conflict updating commerce_hold '{hold.Id}' for charge.refunded event '{evt.EventId}'.");

                updatedHold.Version = hold.Version + 1;
                await TryProjectHoldAsync(updatedHold, ct);
            }
        }

        if (callbackDispatcher is not null)
        {
            var canonicalOrderId = order is null
                ? null
                : CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, order.Id);

            await callbackDispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
                subProductId,
                environment,
                CallbackOrderRefundedType,
                $"{CallbackOrderRefundedType}:{evt.EventId}",
                new
                {
                    paymentIntentId = evt.PaymentIntentId,
                    holdId = hold?.Id,
                    orderId = canonicalOrderId,
                    orderRequestKey = order?.RequestKey,
                    checkoutSessionId,
                    refundId = evt.RefundId,
                    amountMinor = evt.ObjectAmountMinor ?? hold?.AmountMinor ?? order?.TotalMinor,
                    refundedMinor = updatedRefundedMinor,
                }), ct);
        }

        return CommerceWebhookHandleResult.Ok;
    }

    private async Task<CommerceWebhookHandleResult> HandleTransferReversedAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
    {
        CommerceHold? hold = null;
        if (!string.IsNullOrWhiteSpace(evt.TransferGroup)
            && evt.TransferGroup.StartsWith("azoa-hold-", StringComparison.Ordinal))
        {
            var holdId = evt.TransferGroup["azoa-hold-".Length..];
            if (!string.IsNullOrWhiteSpace(holdId))
            {
                var candidate = await store.GetHoldAsync(holdId, ct);
                if (candidate is not null
                    && string.Equals(candidate.Environment, evt.Environment, StringComparison.Ordinal)
                    && string.Equals(candidate.StripeAccountId, evt.StripeAccountId, StringComparison.Ordinal))
                {
                    hold = candidate;
                }
            }
        }

        PayoutInstruction? instruction = null;
        if (!string.IsNullOrWhiteSpace(evt.TransferGroup) || !string.IsNullOrWhiteSpace(evt.TransferId))
        {
            var instKeyFromGroup = !string.IsNullOrWhiteSpace(evt.TransferGroup)
                && evt.TransferGroup.StartsWith("inst:", StringComparison.Ordinal)
                    ? evt.TransferGroup["inst:".Length..]
                    : null;

            var instructions = await store.ListAllPayoutInstructionsAsync(ct);
            instruction = instructions.FirstOrDefault(i =>
                string.Equals(i.Environment, evt.Environment, StringComparison.Ordinal)
                && string.Equals(i.StripeAccountId, evt.StripeAccountId, StringComparison.Ordinal)
                && ((!string.IsNullOrWhiteSpace(evt.TransferId)
                        && string.Equals(i.StripeTransferId, evt.TransferId, StringComparison.Ordinal))
                    || (!string.IsNullOrWhiteSpace(instKeyFromGroup)
                        && string.Equals(
                            CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, i.Id),
                            instKeyFromGroup,
                            StringComparison.Ordinal))));
        }

        if (hold is null && instruction is null)
            return CommerceWebhookHandleResult.Ignored;

        var subProductId = hold?.SubProductId ?? instruction!.SubProductId;
        var environment = hold?.Environment ?? instruction!.Environment;
        var amountMinor = evt.ObjectAmountMinor ?? instruction?.AmountMinor;
        var transferId = evt.TransferId ?? instruction?.StripeTransferId ?? evt.ObjectId;

        if (callbackDispatcher is not null)
        {
            await callbackDispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
                subProductId,
                environment,
                CallbackPayoutReversedType,
                $"{CallbackPayoutReversedType}:{evt.EventId}",
                new
                {
                    transferId,
                    transferGroup = evt.TransferGroup ?? hold?.TransferGroup,
                    amountMinor,
                    holdId = hold?.Id,
                }), ct);
        }

        if (operatorAlerts is not null)
        {
            await operatorAlerts.SendAsync(new OperatorAlert(
                Key: $"commerce-payout-reversed:{subProductId}:{transferId ?? evt.EventId}",
                Severity: "warning",
                Title: "Commerce transfer reversed",
                Summary: $"Transfer '{transferId ?? "unknown"}' (group '{evt.TransferGroup ?? hold?.TransferGroup ?? "none"}', amountMinor={amountMinor?.ToString() ?? "unknown"}) was reversed in sub-product '{subProductId}' ({environment})."), ct);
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
            logger?.LogWarning("Failed to project CommerceEscrowHold holon for refunded hold {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (SurrealStatementException ex)
        {
            logger?.LogWarning("Failed to project CommerceEscrowHold holon for refunded hold {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (TimeoutException ex)
        {
            logger?.LogWarning("Timed out projecting CommerceEscrowHold holon for refunded hold {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            logger?.LogWarning("Network failure projecting CommerceEscrowHold holon for refunded hold {HoldId}: {Message}", hold.Id, ex.Message);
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
