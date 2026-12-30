// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Funds;
using AZOA.WebAPI.Services.Commerce.Ledger;
using AZOA.WebAPI.Services.Commerce.Registration;

namespace AZOA.WebAPI.Services.Commerce.Orders;

/// <summary>Consumes verified <c>checkout.session.completed</c> webhook events for commerce orders.</summary>
public sealed class CommerceOrderWebhookSink(
    ICommerceMoneyStore store,
    TenantFundsService fundsService,
    TimeProvider? clock = null,
    ICommercePartnerCallbackDispatcher? callbackDispatcher = null,
    ILogger<CommerceOrderWebhookSink>? logger = null) : ICommerceWebhookEventSink
{
    public const string EventType = "checkout.session.completed";
    public const string OrderPaidCallbackType = "commerce.order.paid";
    private const long MaxMoneyMinor = 100_000_000_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool Handles(string eventType) => string.Equals(eventType, EventType, StringComparison.Ordinal);

    public async Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (!Handles(evt.EventType))
            return CommerceWebhookHandleResult.Ignored;

        var claim = !string.IsNullOrWhiteSpace(evt.CheckoutSessionId)
            ? await store.FindClaimByCheckoutSessionAsync(evt.Environment, evt.StripeAccountId, evt.CheckoutSessionId, ct)
            : null;
        if (claim is null && !string.IsNullOrWhiteSpace(evt.PaymentIntentId))
            claim = await store.FindClaimByPaymentIntentAsync(evt.Environment, evt.StripeAccountId, evt.PaymentIntentId, ct);
        if (claim is null)
            return CommerceWebhookHandleResult.Ignored;

        var order = await store.GetOrderAsync(claim.OrderId, ct);
        if (order is null)
            return CommerceWebhookHandleResult.Ignored;

        // CRITICAL-4 / I9: require re-fetched CheckoutSession and strict server-side verification.
        if (evt.CheckoutSession is null)
            return CommerceWebhookHandleResult.Retry("Missing checkout session on checkout.session.completed.");

        var session = evt.CheckoutSession;
        if (string.Equals(session.PaymentStatus, "unpaid", StringComparison.OrdinalIgnoreCase))
            return CommerceWebhookHandleResult.Ignored;

        if (!string.Equals(session.Status, "complete", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(session.Currency, "usd", StringComparison.OrdinalIgnoreCase)
            || session.AmountTotalMinor is not { } verifiedAmountMinor
            || verifiedAmountMinor != order.TotalMinor)
        {
            logger?.LogWarning(
                "Refusing checkout.session.completed for order {OrderId} (event {EventId}): status={Status}, payment_status={PaymentStatus}, currency={Currency}, amount_total={AmountTotal}, expected_total={ExpectedTotal}.",
                order.Id, evt.EventId, session.Status, session.PaymentStatus, session.Currency, session.AmountTotalMinor, order.TotalMinor);
            return CommerceWebhookHandleResult.Ignored;
        }

        var paymentIntentId = evt.PaymentIntentId
            ?? session.PaymentIntentId
            ?? claim.StripePaymentIntentId;
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            return CommerceWebhookHandleResult.Retry("Missing payment intent id on checkout.session.completed.");

        var orderKey = CommerceRecordIds.KeyOf(CommerceOrder.SchemaNameConst, order.Id);
        var canonicalOrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderKey);
        var canonicalBindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, order.BindingId);
        var now = _clock.GetUtcNow();

        // HIGH-5: idempotent convergence (never short-circuit on existingPayment).
        var existingPayment = await store.FindPaymentByIntentAsync(evt.Environment, evt.StripeAccountId, paymentIntentId, ct);
        if (existingPayment is null)
        {
            await store.TryCreatePaymentAsync(new CommercePayment
            {
                Id = CommerceHashChain.HashPayload($"payment:{orderKey}"),
                OrderId = canonicalOrderId,
                SubProductId = order.SubProductId,
                Environment = order.Environment,
                BindingId = canonicalBindingId,
                StripeAccountId = evt.StripeAccountId,
                StripePaymentIntentId = paymentIntentId,
                StripeChargeId = evt.ChargeId,
                AmountMinor = verifiedAmountMinor,
                FeeMinor = 0,
                Currency = "USD",
                Status = "paid",
                Version = 0,
                CreatedAt = now,
            }, ct);
        }

        if (string.Equals(order.Status, "open", StringComparison.Ordinal))
            await store.UpdateOrderStatusAsync(order.Id, "paid", ct);

        if (!string.Equals(claim.Status, "created", StringComparison.Ordinal)
            || !string.Equals(claim.StripePaymentIntentId, paymentIntentId, StringComparison.Ordinal))
        {
            await store.UpdatePaymentClaimAsync(claim.Id, "created", evt.CheckoutSessionId ?? claim.StripeCheckoutSessionId, paymentIntentId, ct);
        }

        // Single-slice Phase 0a-i settlement readiness: post charge_available idempotently.
        await fundsService.AppendEventAsync(
            order.SubProductId,
            order.Environment,
            canonicalBindingId,
            "charge_available",
            verifiedAmountMinor,
            paymentIntentId,
            ct: ct);

        // NEW-MEDIUM-1: skip allocation/earning creation and callback when order is refunded/canceled or a succeeded refund exists.
        var existingRefunds = await store.ListRefundsByOrderAsync(order.Id, ct);
        if (order.Status is "refunded" or "canceled"
            || existingRefunds.Any(r => string.Equals(r.Status, "succeeded", StringComparison.Ordinal)))
        {
            return CommerceWebhookHandleResult.Ok;
        }

        var policy = await store.GetPolicyVersionAsync(order.SubProductId, order.PolicyVersion, ct);
        var rules = CommerceSubProductService.ReadPolicyRules(policy);
        var lines = await store.ListOrderLinesAsync(order.Id, ct);

        long shippingMinor = ReadNonNegativeMinor(session.Metadata, "shipping_minor");
        long taxMinor = ReadNonNegativeMinor(session.Metadata, "tax_minor");
        bool shippingTaxExceedsTotal;
        try
        {
            shippingTaxExceedsTotal = checked(shippingMinor + taxMinor) > verifiedAmountMinor;
        }
        catch (OverflowException)
        {
            shippingTaxExceedsTotal = true;
        }
        if (shippingTaxExceedsTotal)
        {
            logger?.LogWarning(
                "Refusing checkout.session.completed metadata for order {OrderId} (event {EventId}): shipping ({Shipping}) + tax ({Tax}) exceeds amount_total ({Total}).",
                order.Id, evt.EventId, shippingMinor, taxMinor, verifiedAmountMinor);
            shippingMinor = 0;
            taxMinor = 0;
        }

        // NEW-M3: apportion shipping across ALL lines (house + seller) so platform retains the house shipping share.
        var shippingSharesByLineNo = AllocateShippingLargestRemainder(lines, shippingMinor);

        // Identify eligible seller lines and apply half-up fee rounding (zero fee on shipping).
        var sellerEntries = new List<(CommerceOrderLine Line, string CanonicalPayeeId, long NetItemMinor)>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.PayeeId))
                continue;
            var payee = await store.GetPayeeAsync(line.PayeeId, ct);
            if (!IsEligibleOrderPayee(payee, order, canonicalBindingId))
                continue;
            var feeMinor = (long)(((Int128)line.AmountMinor * rules.SellerFeeBps + 5_000) / 10_000);
            var sellerNet = Math.Max(0, line.AmountMinor - feeMinor);
            sellerEntries.Add((line, CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, payee!.Id), sellerNet));
        }

        long totalAllocatedToPayees = 0;

        for (var i = 0; i < sellerEntries.Count; i++)
        {
            var entry = sellerEntries[i];
            var shippingShare = shippingSharesByLineNo.GetValueOrDefault(entry.Line.LineNo);
            var sellerTotal = entry.NetItemMinor + shippingShare;
            if (sellerTotal <= 0)
                continue;
            if (totalAllocatedToPayees + sellerTotal > verifiedAmountMinor)
            {
                logger?.LogWarning(
                    "Skipping seller allocation on order {OrderId} line {LineNo}: would exceed verified amount_total {Total}.",
                    order.Id, entry.Line.LineNo, verifiedAmountMinor);
                continue;
            }

            var allocKey = CommerceHashChain.HashPayload($"alloc:order:{orderKey}:line:{entry.Line.LineNo}");
            var canonicalAllocId = CommerceRecordIds.Canonical(CommerceAllocation.SchemaNameConst, allocKey);
            var canonicalLineId = CommerceRecordIds.Canonical(CommerceOrderLine.SchemaNameConst, entry.Line.Id);
            var canonicalPayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, entry.CanonicalPayeeId);

            await store.TryCreateAllocationAsync(new CommerceAllocation
            {
                Id = allocKey,
                OrderId = canonicalOrderId,
                OrderLineId = canonicalLineId,
                SubProductId = order.SubProductId,
                Environment = order.Environment,
                BindingId = canonicalBindingId,
                Party = "payee",
                PayeeId = canonicalPayeeId,
                AmountMinor = sellerTotal,
                CreatedAt = now,
            }, ct);

            var earningKey = CommerceHashChain.HashPayload($"earning:order:{orderKey}:line:{entry.Line.LineNo}");
            var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earningKey);
            await store.TryCreateEarningAsync(new CommerceEarning
            {
                Id = earningKey,
                AllocationId = canonicalAllocId,
                OrderId = canonicalOrderId,
                PayeeId = canonicalPayeeId,
                SubProductId = order.SubProductId,
                Environment = order.Environment,
                BindingId = canonicalBindingId,
                AmountMinor = sellerTotal,
                Status = "held",
                Version = 0,
                CreatedAt = now,
            }, ct);

            await fundsService.AppendPayeeLedgerEventAsync(
                order.SubProductId,
                order.Environment,
                canonicalBindingId,
                "held",
                entry.CanonicalPayeeId,
                canonicalEarningId,
                canonicalOrderId,
                sellerTotal,
                $"held:{canonicalEarningId}",
                ct);

            totalAllocatedToPayees += sellerTotal;
        }

        // Optional affiliate attribution from session metadata or order line (zero allocation on shipping/tax).
        string? affiliatePayeeId = null;
        if (session.Metadata is { } sessionMeta
            && sessionMeta.TryGetValue("affiliate_payee_id", out var metaAff)
            && !string.IsNullOrWhiteSpace(metaAff))
        {
            affiliatePayeeId = metaAff.Trim();
        }
        else
        {
            affiliatePayeeId = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.AttributedPayeeId))?.AttributedPayeeId;
        }

        if (!string.IsNullOrWhiteSpace(affiliatePayeeId))
        {
            var itemSubtotal = Math.Max(0, checked(verifiedAmountMinor - shippingMinor - taxMinor));
            long affiliateAmount = 0;
            if (session.Metadata is { } meta
                && meta.TryGetValue("affiliate_commission_minor", out var commStr)
                && long.TryParse(commStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedComm)
                && parsedComm > 0
                && parsedComm <= MaxMoneyMinor)
            {
                affiliateAmount = parsedComm;
            }
            else if (rules.AffiliateCommissionBps > 0)
            {
                affiliateAmount = itemSubtotal * rules.AffiliateCommissionBps / 10_000;
            }

            if (affiliateAmount > 0 && totalAllocatedToPayees + affiliateAmount <= verifiedAmountMinor)
            {
                var affPayee = await store.GetPayeeAsync(affiliatePayeeId, ct);
                if (IsEligibleOrderPayee(affPayee, order, canonicalBindingId))
                {
                    var canonicalAffPayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, affPayee!.Id);
                    var allocKey = CommerceHashChain.HashPayload($"alloc:order:{orderKey}:affiliate");
                    var canonicalAllocId = CommerceRecordIds.Canonical(CommerceAllocation.SchemaNameConst, allocKey);
                    await store.TryCreateAllocationAsync(new CommerceAllocation
                    {
                        Id = allocKey,
                        OrderId = canonicalOrderId,
                        SubProductId = order.SubProductId,
                        Environment = order.Environment,
                        BindingId = canonicalBindingId,
                        Party = "affiliate",
                        PayeeId = canonicalAffPayeeId,
                        AmountMinor = affiliateAmount,
                        CreatedAt = now,
                    }, ct);

                    var earningKey = CommerceHashChain.HashPayload($"earning:order:{orderKey}:affiliate");
                    var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earningKey);
                    await store.TryCreateEarningAsync(new CommerceEarning
                    {
                        Id = earningKey,
                        AllocationId = canonicalAllocId,
                        OrderId = canonicalOrderId,
                        PayeeId = canonicalAffPayeeId,
                        SubProductId = order.SubProductId,
                        Environment = order.Environment,
                        BindingId = canonicalBindingId,
                        AmountMinor = affiliateAmount,
                        Status = "held",
                        Version = 0,
                        CreatedAt = now,
                    }, ct);

                    await fundsService.AppendPayeeLedgerEventAsync(
                        order.SubProductId,
                        order.Environment,
                        canonicalBindingId,
                        "held",
                        canonicalAffPayeeId,
                        canonicalEarningId,
                        canonicalOrderId,
                        affiliateAmount,
                        $"held:{canonicalEarningId}",
                        ct);

                    totalAllocatedToPayees += affiliateAmount;
                }
            }
        }

        // Defensive I9 invariant check.
        if (totalAllocatedToPayees > verifiedAmountMinor)
        {
            logger?.LogError(
                "Allocation invariant violation on order {OrderId}: allocated {Allocated} exceeds amount_total {Total}.",
                order.Id, totalAllocatedToPayees, verifiedAmountMinor);
        }

        // C4: notify partner callback endpoint best-effort (never throws).
        if (callbackDispatcher is not null && order.Status is not ("refunded" or "canceled"))
        {
            await callbackDispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
                order.SubProductId,
                order.Environment,
                OrderPaidCallbackType,
                $"{OrderPaidCallbackType}:{orderKey}",
                new
                {
                    requestKey = order.RequestKey,
                    orderId = canonicalOrderId,
                    checkoutSessionId = session.Id,
                    paymentIntentId,
                    amountMinor = verifiedAmountMinor,
                    currency = "USD",
                    customerEmail = session.CustomerEmail,
                }), ct);
        }

        return CommerceWebhookHandleResult.Ok;
    }

    private static bool IsEligibleOrderPayee(CommercePayee? payee, CommerceOrder order, string canonicalBindingId)
    {
        if (payee is null || payee.Status is "invited" or "suspended" or "offboarded")
            return false;
        var payeeBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, payee.BindingId);
        return string.Equals(payee.SubProductId, order.SubProductId, StringComparison.Ordinal)
            && string.Equals(payee.Environment, order.Environment, StringComparison.Ordinal)
            && string.Equals(payeeBinding, canonicalBindingId, StringComparison.Ordinal);
    }

    private static long ReadNonNegativeMinor(IReadOnlyDictionary<string, string>? metadata, string key)
        => metadata is not null
            && metadata.TryGetValue(key, out var raw)
            && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value > 0
            && value <= MaxMoneyMinor
                ? value
                : 0;

    private static Dictionary<long, long> AllocateShippingLargestRemainder(
        IReadOnlyList<CommerceOrderLine> lines,
        long shippingMinor)
    {
        var shares = new Dictionary<long, long>(lines.Count);
        if (shippingMinor <= 0 || lines.Count == 0)
            return shares;

        var totalGross = lines.Sum(l => Math.Max(0, l.AmountMinor));
        if (totalGross <= 0)
            return shares;

        var remainders = new (long LineNo, long Remainder)[lines.Count];
        long distributed = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var gross = Math.Max(0, lines[i].AmountMinor);
            var numerator = (Int128)shippingMinor * gross;
            var quotient = (long)(numerator / totalGross);
            var remainder = (long)(numerator % totalGross);
            shares[lines[i].LineNo] = quotient;
            distributed += quotient;
            remainders[i] = (lines[i].LineNo, remainder);
        }

        var leftover = shippingMinor - distributed;
        foreach (var item in remainders.OrderByDescending(r => r.Remainder).ThenBy(r => r.LineNo))
        {
            if (leftover <= 0)
                break;
            shares[item.LineNo]++;
            leftover--;
        }

        return shares;
    }
}
