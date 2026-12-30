// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Funds;
using AZOA.WebAPI.Services.Commerce.Ledger;

namespace AZOA.WebAPI.Services.Commerce.Refunds;

public sealed record CreateCommerceRefundRequest(string RequestKey, long? AmountMinor = null);

public sealed record CommerceRefundOutcomeResponse(
    string RefundId,
    string OrderId,
    string Status,
    long AmountMinor,
    string? StripeRefundId,
    bool AwaitsCredentials,
    int ReversalsSucceeded,
    int ReversalShortfalls,
    int ReversalsFailed = 0,
    IReadOnlyList<string>? Warnings = null);

/// <summary>Executes full refunds with pre-payout guards, O35 awaiting_credentials parking, find-first resume, and exact transfer reversal.</summary>
public sealed class CommerceRefundService(
    ICommerceMoneyStore store,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient,
    TenantFundsService fundsService,
    TimeProvider? clock = null,
    ICommercePartnerCallbackDispatcher? callbackDispatcher = null,
    ILogger<CommerceRefundService>? logger = null)
{
    public const string PayoutInFlightCode = "payout_in_flight";
    public const string OrderRefundedCallbackType = "commerce.order.refunded";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AZOAResult<CommerceRefundOutcomeResponse>> RefundOrderAsync(
        string subProductId,
        string orderId,
        CreateCommerceRefundRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RequestKey))
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode("RequestKey is required.", AzoaErrorCodes.InvalidRequest);

        var order = await store.GetOrderAsync(orderId, ct);
        if (order is null || !string.Equals(order.SubProductId, subProductId, StringComparison.Ordinal))
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode("Order not found.", AzoaErrorCodes.NotFound);

        var payment = await store.FindPaymentByOrderAsync(order.Id, ct);
        if (payment is null)
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode("Order has no captured payment to refund.", AzoaErrorCodes.Conflict);

        var requestKey = request.RequestKey.Trim();
        var canonicalOrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, order.Id);
        var canonicalPaymentId = CommerceRecordIds.Canonical(CommercePayment.SchemaNameConst, payment.Id);
        var canonicalBindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, payment.BindingId);

        var refund = await store.FindRefundByRequestKeyAsync(order.Id, requestKey, ct);
        if (refund is not null)
        {
            if (request.AmountMinor is not null && request.AmountMinor.Value != refund.AmountMinor)
            {
                return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                    "RequestKey was already used with a different refund amount.",
                    AzoaErrorCodes.Conflict);
            }
            if (string.Equals(refund.Status, "succeeded", StringComparison.Ordinal))
            {
                return AZOAResult<CommerceRefundOutcomeResponse>.Success(new CommerceRefundOutcomeResponse(
                    CommerceRecordIds.Canonical(CommerceRefund.SchemaNameConst, refund.Id),
                    canonicalOrderId,
                    refund.Status,
                    refund.AmountMinor,
                    refund.StripeRefundId,
                    false,
                    0,
                    0));
            }
        }
        else
        {
            // HIGH-3: Phase 0a-i enforces full refunds only.
            if (request.AmountMinor is not null && request.AmountMinor.Value != payment.AmountMinor)
            {
                return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                    "Only full refunds matching the payment amount are supported in Phase 0a-i.",
                    AzoaErrorCodes.InvalidRequest);
            }

            var existingOrderRefunds = await store.ListRefundsByOrderAsync(order.Id, ct);
            if (existingOrderRefunds.Any(r => r.Status is not ("failed" or "canceled")))
            {
                return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                    "An active or completed refund already exists for this order.",
                    AzoaErrorCodes.Conflict);
            }
        }

        // CRITICAL-2: refuse refund initiation/execution while any earning on the order has a payout in flight.
        var orderEarnings = await store.ListEarningsByOrderAsync(order.Id, ct);
        if (orderEarnings.Any(e => string.Equals(e.Status, "instructed", StringComparison.Ordinal)))
        {
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                "Refund cannot proceed while a payout is in flight for an earning on this order.",
                PayoutInFlightCode);
        }

        var wasAwaitingCredentials = refund is not null && string.Equals(refund.Status, "awaiting_credentials", StringComparison.Ordinal);
        var wasPending = refund is not null && string.Equals(refund.Status, "pending", StringComparison.Ordinal);

        if (refund is null)
        {
            var refundKey = CommerceHashChain.NewKey();
            refund = new CommerceRefund
            {
                Id = refundKey,
                OrderId = canonicalOrderId,
                PaymentId = canonicalPaymentId,
                SubProductId = order.SubProductId,
                Environment = order.Environment,
                BindingId = canonicalBindingId,
                StripeAccountId = payment.StripeAccountId,
                RequestKey = requestKey,
                CreationToken = CommerceHashChain.NewKey(),
                AmountMinor = payment.AmountMinor,
                Status = "requested",
                Version = 0,
                CreatedAt = _clock.GetUtcNow(),
            };
            await store.CreateRefundAsync(refund, ct);
        }

        var refundKeyOnly = CommerceRecordIds.KeyOf(CommerceRefund.SchemaNameConst, refund.Id);
        var canonicalRefundId = CommerceRecordIds.Canonical(CommerceRefund.SchemaNameConst, refundKeyOnly);
        var bindingRow = new CommerceBindingRow(canonicalBindingId, order.SubProductId, order.Environment);
        var parentRow = new CommerceParentRow(CommercePayment.SchemaNameConst, payment.Id);

        var tailResolution = await resolver.ResolveForTailAsync(bindingRow, parentRow, CommerceTailKind.Refund, ct);
        if (!tailResolution.Resolved)
        {
            if (tailResolution.Refusal?.AwaitsCredentials == true)
            {
                if (!wasPending)
                    await store.UpdateRefundAsync(refund.Id, "awaiting_credentials", null, ct);
                return wasPending
                    ? AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                        tailResolution.Refusal?.Message ?? "Unable to resolve refund credentials for pending refund.",
                        AzoaErrorCodes.DependencyUnavailable,
                        new CommerceRefundOutcomeResponse(canonicalRefundId, canonicalOrderId, "pending", refund.AmountMinor, refund.StripeRefundId, false, 0, 0))
                    : AZOAResult<CommerceRefundOutcomeResponse>.Success(new CommerceRefundOutcomeResponse(
                        canonicalRefundId,
                        canonicalOrderId,
                        "awaiting_credentials",
                        refund.AmountMinor,
                        null,
                        true,
                        0,
                        0), "Refund parked awaiting credentials.");
            }
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                tailResolution.Refusal?.Message ?? "Unable to resolve refund credentials.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var tailCtx = tailResolution.Context!;
        string? providerRefundId = null;
        string? providerRefundStatus = null;

        // HIGH-3: find-first when resuming awaiting_credentials OR pending, matching strictly on metadata azoa_refund_id.
        if (wasAwaitingCredentials || wasPending)
        {
            var listCall = await stripeClient.ListRefundsByPaymentIntentAsync(tailCtx, payment.StripePaymentIntentId, ct);
            if (!listCall.Succeeded || listCall.Outcome?.Value is null)
            {
                if (wasPending)
                {
                    return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                        "Unable to verify prior pending refund status via find-first lookup.",
                        AzoaErrorCodes.DependencyUnavailable,
                        new CommerceRefundOutcomeResponse(canonicalRefundId, canonicalOrderId, "pending", refund.AmountMinor, refund.StripeRefundId, false, 0, 0));
                }
            }
            else
            {
                var existingList = listCall.Outcome.Value;
                var match = existingList.Refunds.FirstOrDefault(r =>
                    r.Metadata.TryGetValue("azoa_refund_id", out var rid)
                    && string.Equals(rid, canonicalRefundId, StringComparison.Ordinal));
                if (match is not null)
                {
                    providerRefundId = match.Id;
                    providerRefundStatus = match.Status;
                }
                else if (existingList.HasMore && wasPending)
                {
                    return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                        "Refund list was truncated while verifying a pending refund; leaving pending.",
                        AzoaErrorCodes.DependencyUnavailable,
                        new CommerceRefundOutcomeResponse(canonicalRefundId, canonicalOrderId, "pending", refund.AmountMinor, refund.StripeRefundId, false, 0, 0));
                }
            }
        }

        if (providerRefundId is null)
        {
            // NEW-CRITICAL-1 / I10: CAS-bump TenantFunds.Version before initiating refund at Stripe to serialize against payouts.
            await fundsService.EnsureInitializedAsync(order.SubProductId, order.Environment, canonicalBindingId, ct);
            var fundsRow = await store.GetTenantFundsAsync(order.SubProductId, order.Environment, canonicalBindingId, ct);
            if (fundsRow is null || !await store.TryBumpTenantFundsVersionAsync(
                order.SubProductId, order.Environment, canonicalBindingId, fundsRow.Version, _clock.GetUtcNow(), ct))
            {
                return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                    "Concurrent payout or refund modified tenant funds; retry.",
                    AzoaErrorCodes.Conflict);
            }

            var refundCall = await stripeClient.CreateRefundAsync(tailCtx, new CommerceRefundRequest(
                PaymentIntentId: payment.StripePaymentIntentId,
                AmountMinor: refund.AmountMinor,
                OrderId: canonicalOrderId,
                RefundId: canonicalRefundId,
                IdempotencyKey: $"azoa-cx-ref-{refundKeyOnly}-{refund.CreationToken}"), ct);

            if (!refundCall.Succeeded || refundCall.Outcome?.Value is null)
            {
                var status = refundCall.Outcome?.Kind == StripeOutcomeKind.Refused ? "failed" : "pending";
                await store.UpdateRefundAsync(refund.Id, status, null, ct);
                var reason = refundCall.Refusal?.Message ?? refundCall.Outcome?.Detail.Code ?? "refund_failed";
                return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                    $"Refund did not succeed: {reason}",
                    AzoaErrorCodes.DependencyUnavailable,
                    new CommerceRefundOutcomeResponse(canonicalRefundId, canonicalOrderId, status, refund.AmountMinor, null, false, 0, 0));
            }
            providerRefundId = refundCall.Outcome.Value.Id;
            providerRefundStatus = refundCall.Outcome.Value.Status;
        }

        // NEW-HIGH-3: inspect provider refund status before debiting TenantFunds or reversing earnings/transfers.
        var normalizedProviderStatus = providerRefundStatus?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalizedProviderStatus is "failed" or "canceled")
        {
            await store.UpdateRefundAsync(refund.Id, "failed", providerRefundId, ct);
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                $"Refund ended with status '{normalizedProviderStatus}' at provider.",
                AzoaErrorCodes.DependencyUnavailable,
                new CommerceRefundOutcomeResponse(canonicalRefundId, canonicalOrderId, "failed", refund.AmountMinor, providerRefundId, false, 0, 0));
        }
        if (normalizedProviderStatus is "pending" or "requires_action")
        {
            await store.UpdateRefundAsync(refund.Id, "pending", providerRefundId, ct);
            return AZOAResult<CommerceRefundOutcomeResponse>.Success(new CommerceRefundOutcomeResponse(
                canonicalRefundId,
                canonicalOrderId,
                "pending",
                refund.AmountMinor,
                providerRefundId,
                false,
                0,
                0), $"Refund is {normalizedProviderStatus} at provider.");
        }
        if (!string.Equals(normalizedProviderStatus, "succeeded", StringComparison.Ordinal))
        {
            await store.UpdateRefundAsync(refund.Id, "pending", providerRefundId, ct);
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                $"Unexpected provider refund status '{normalizedProviderStatus}'; keeping refund pending.",
                AzoaErrorCodes.DependencyUnavailable,
                new CommerceRefundOutcomeResponse(canonicalRefundId, canonicalOrderId, "pending", refund.AmountMinor, providerRefundId, false, 0, 0));
        }

        // NEW-HIGH-2: persist 'pending' (with StripeRefundId) FIRST; only mark 'succeeded' after all ledger & reversal steps finish.
        await store.UpdateRefundAsync(refund.Id, "pending", providerRefundId, ct);

        // NEW-CRITICAL-1: fail closed if an earning transitioned to 'instructed' while the provider refund call was in flight.
        orderEarnings = await store.ListEarningsByOrderAsync(order.Id, ct);
        if (orderEarnings.Any(e => string.Equals(e.Status, "instructed", StringComparison.Ordinal)))
        {
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                "Refund succeeded at provider while a payout is in flight for an earning on this order; keeping refund pending until payout settles.",
                PayoutInFlightCode,
                new CommerceRefundOutcomeResponse(canonicalRefundId, canonicalOrderId, "pending", refund.AmountMinor, providerRefundId, false, 0, 0));
        }

        await store.UpdatePaymentStatusAsync(payment.Id, "refunded", ct);
        await store.UpdateOrderStatusAsync(order.Id, "refunded", ct);

        await fundsService.AppendEventAsync(
            order.SubProductId,
            order.Environment,
            canonicalBindingId,
            "refund",
            -refund.AmountMinor,
            providerRefundId,
            ct: ct);

        // CRITICAL-2: reverse all pre-payout earnings ('accrued', 'held', 'releasable') with refund_debit ledger events.
        foreach (var earning in orderEarnings.Where(e => e.Status is "accrued" or "held" or "releasable"))
        {
            var transitioned = await store.TryUpdateEarningStatusAsync(earning.Id, earning.Status, "reversed", ct);
            if (!transitioned)
                continue;

            var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earning.Id);
            await fundsService.AppendPayeeLedgerEventAsync(
                order.SubProductId,
                order.Environment,
                canonicalBindingId,
                "refund_debit",
                earning.PayeeId,
                canonicalEarningId,
                canonicalOrderId,
                -earning.AmountMinor,
                $"refund_debit:{canonicalRefundId}:{canonicalEarningId}",
                ct);
        }

        // HIGH-3: reverse transfers for paid earnings using each earning's exact 'transferred:{transferId}:{canonicalEarningId}' event.
        int reversalsSucceeded = 0;
        int reversalShortfalls = 0;
        int reversalsFailed = 0;
        var warnings = new List<string>();
        var scopeLedgerEvents = await store.ListLedgerEventsByScopeAsync(order.SubProductId, order.Environment, ct);
        var paidEarnings = orderEarnings
            .Where(e => string.Equals(e.Status, "paid", StringComparison.Ordinal))
            .ToList();

        foreach (var earning in paidEarnings)
        {
            var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earning.Id);
            var transferPrefix = "transferred:";
            var transferSuffix = ":" + canonicalEarningId;
            var transferredEvent = scopeLedgerEvents.FirstOrDefault(le =>
                string.Equals(le.Kind, "transferred", StringComparison.Ordinal)
                && string.Equals(le.EarningId, canonicalEarningId, StringComparison.Ordinal)
                && le.IdempotencyKey.StartsWith(transferPrefix, StringComparison.Ordinal)
                && le.IdempotencyKey.EndsWith(transferSuffix, StringComparison.Ordinal));

            if (transferredEvent is null)
            {
                var msg = $"Missing exact transferred ledger event for paid earning '{canonicalEarningId}'.";
                logger?.LogError("Refund {RefundId} on order {OrderId}: {Message}", canonicalRefundId, canonicalOrderId, msg);
                warnings.Add(msg);
                reversalsFailed++;
                continue;
            }

            var transferId = transferredEvent.IdempotencyKey[transferPrefix.Length..^transferSuffix.Length];
            var payeeInstructions = await store.ListPayoutInstructionsByPayeeAsync(earning.PayeeId, ct);
            var instruction = payeeInstructions.FirstOrDefault(i =>
                string.Equals(i.StripeTransferId, transferId, StringComparison.Ordinal));

            if (instruction is null)
            {
                var msg = $"Missing payout instruction for transfer '{transferId}' (earning '{canonicalEarningId}').";
                logger?.LogError("Refund {RefundId} on order {OrderId}: {Message}", canonicalRefundId, canonicalOrderId, msg);
                warnings.Add(msg);
                reversalsFailed++;
                continue;
            }

            var revResolution = await resolver.ResolveForTailAsync(
                bindingRow,
                new CommerceParentRow(PayoutInstruction.SchemaNameConst, instruction.Id),
                CommerceTailKind.TransferReversal,
                ct);
            if (!revResolution.Resolved)
            {
                var msg = $"Unable to resolve reversal credentials for transfer '{transferId}': {revResolution.Refusal?.Message}";
                logger?.LogError("Refund {RefundId} on order {OrderId}: {Message}", canonicalRefundId, canonicalOrderId, msg);
                warnings.Add(msg);
                reversalsFailed++;
                continue;
            }

            var revCall = await stripeClient.ReverseTransferAsync(revResolution.Context!, new CommerceReversalRequest(
                TransferId: transferId,
                AmountMinorUnits: earning.AmountMinor,
                IntentId: refundKeyOnly,
                IdempotencyKey: $"azoa-cx-rev-{refundKeyOnly}-{earning.Id}"), ct);

            if (revCall.Succeeded && revCall.Outcome?.Value is { } reversal)
            {
                await store.UpdateEarningStatusAsync(earning.Id, "reversed", ct);
                await fundsService.AppendPayeeLedgerEventAsync(
                    order.SubProductId,
                    order.Environment,
                    canonicalBindingId,
                    "transfer_reversed",
                    earning.PayeeId,
                    canonicalEarningId,
                    canonicalOrderId,
                    -earning.AmountMinor,
                    $"rev:{reversal.Id}:{canonicalEarningId}",
                    ct);
                await fundsService.AppendEventAsync(
                    order.SubProductId,
                    order.Environment,
                    canonicalBindingId,
                    "reversal_in",
                    earning.AmountMinor,
                    reversal.Id,
                    ct: ct);
                reversalsSucceeded++;
            }
            else if (revCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.ConnectedBalanceInsufficient })
            {
                // O36 Stripe-managed risk: post reversal_shortfall and hold ONLY this sub-product's payee row.
                var shortfallRef = $"shortfall:{refundKeyOnly}:{earning.Id}";
                await fundsService.AppendEventAsync(
                    order.SubProductId,
                    order.Environment,
                    canonicalBindingId,
                    "reversal_shortfall",
                    -earning.AmountMinor,
                    shortfallRef,
                    ct: ct);

                await fundsService.AppendPayeeLedgerEventAsync(
                    order.SubProductId,
                    order.Environment,
                    canonicalBindingId,
                    "reversal_shortfall",
                    earning.PayeeId,
                    canonicalEarningId,
                    canonicalOrderId,
                    -earning.AmountMinor,
                    shortfallRef,
                    ct);

                var payee = await store.GetPayeeAsync(earning.PayeeId, ct);
                if (payee is not null && string.Equals(payee.SubProductId, order.SubProductId, StringComparison.Ordinal))
                    await store.UpdatePayeeStatusAsync(payee.Id, "held", payee.Version, ct);

                reversalShortfalls++;
            }
            else
            {
                var detail = revCall.Refusal?.Message ?? revCall.Outcome?.Detail.Code ?? revCall.Outcome?.Kind.ToString() ?? "unknown_error";
                var msg = $"Transfer reversal failed for transfer '{transferId}' (earning '{canonicalEarningId}'): {detail}";
                logger?.LogError("Refund {RefundId} on order {OrderId}: {Message}", canonicalRefundId, canonicalOrderId, msg);
                warnings.Add(msg);
                reversalsFailed++;
            }
        }

        // NEW-HIGH-2: only mark terminal 'succeeded' after all ledger updates and transfer reversals complete cleanly.
        if (reversalsFailed > 0)
        {
            return AZOAResult<CommerceRefundOutcomeResponse>.FailureWithCode(
                $"Refund completed at provider, but {reversalsFailed} transfer reversal(s) failed; refund remains pending for retry.",
                AzoaErrorCodes.DependencyUnavailable,
                new CommerceRefundOutcomeResponse(
                    canonicalRefundId,
                    canonicalOrderId,
                    "pending",
                    refund.AmountMinor,
                    providerRefundId,
                    false,
                    reversalsSucceeded,
                    reversalShortfalls,
                    reversalsFailed,
                    warnings.Count > 0 ? warnings : null));
        }

        await store.UpdateRefundAsync(refund.Id, "succeeded", providerRefundId, ct);

        // C4: notify partner callback endpoint best-effort (never throws).
        if (callbackDispatcher is not null)
        {
            var checkoutSessionId = (await store.GetClaimByOrderAsync(order.Id, ct))?.StripeCheckoutSessionId;
            await callbackDispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
                order.SubProductId,
                order.Environment,
                OrderRefundedCallbackType,
                $"{OrderRefundedCallbackType}:{refundKeyOnly}",
                new
                {
                    requestKey = order.RequestKey,
                    orderRequestKey = order.RequestKey,
                    refundRequestKey = refund.RequestKey,
                    checkoutSessionId,
                    orderId = canonicalOrderId,
                    refundId = canonicalRefundId,
                    amountMinor = refund.AmountMinor,
                    currency = "USD",
                }), ct);
        }

        return AZOAResult<CommerceRefundOutcomeResponse>.Success(new CommerceRefundOutcomeResponse(
            canonicalRefundId,
            canonicalOrderId,
            "succeeded",
            refund.AmountMinor,
            providerRefundId,
            false,
            reversalsSucceeded,
            reversalShortfalls,
            reversalsFailed,
            warnings.Count > 0 ? warnings : null));
    }
}
