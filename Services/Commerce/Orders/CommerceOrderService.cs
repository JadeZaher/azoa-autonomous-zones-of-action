// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Text.Json;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Ledger;
using AZOA.WebAPI.Services.Commerce.Payees;
using AZOA.WebAPI.Services.Commerce.Registration;

namespace AZOA.WebAPI.Services.Commerce.Orders;

public sealed record CreateCommerceOrderLineRequest(
    string ProductRef,
    string Name,
    long UnitMinor,
    long Quantity,
    string Currency = "USD",
    string? PayeeId = null,
    string? ItemClass = "goods",
    string? WorkId = null,
    string? PayeeSubject = null);

public sealed record CreateCommerceOrderRequest(
    string Environment,
    string RequestKey,
    IReadOnlyList<CreateCommerceOrderLineRequest> Lines,
    string SuccessUrl,
    string CancelUrl,
    string? BuyerUserId = null,
    string? CustomerEmail = null,
    string? AffiliatePayeeId = null,
    long? AffiliateCommissionMinor = null,
    long ShippingMinor = 0,
    long TaxMinor = 0,
    string Currency = "USD",
    string? AffiliatePayeeSubject = null);

public sealed record CreateCommerceOrderResponse(
    string OrderId,
    string ClaimId,
    string? CheckoutSessionId,
    string? CheckoutUrl,
    string Status);

public sealed record CommerceOrderDetailResponse(
    CommerceOrder Order,
    IReadOnlyList<CommerceOrderLine> Lines,
    CommercePaymentClaim? Claim,
    CommercePayment? Payment,
    IReadOnlyList<CommerceEarning> Earnings,
    IReadOnlyList<CommerceRefund> Refunds);

/// <summary>Creates commerce orders with GC5 goods-only gating, claim-before-call (I1), and idempotency.</summary>
public sealed class CommerceOrderService(
    ICommerceMoneyStore store,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient,
    TimeProvider? clock = null)
{
    public const string CounselApprovalRequiredCode = "counsel_approval_required";
    private const long MaxMoneyMinor = 100_000_000_000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AZOAResult<CreateCommerceOrderResponse>> CreateOrderAsync(
        string subProductId,
        CreateCommerceOrderRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.RequestKey))
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("RequestKey is required.", AzoaErrorCodes.InvalidRequest);
        if (request.Lines is not { Count: > 0 })
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("At least one order line is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (!string.Equals(request.Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase))
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("Only USD currency is supported.", AzoaErrorCodes.InvalidRequest);

        if (request.ShippingMinor < 0 || request.TaxMinor < 0)
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("ShippingMinor and TaxMinor must be non-negative.", AzoaErrorCodes.InvalidRequest);

        if (request.AffiliateCommissionMinor is < 0)
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("AffiliateCommissionMinor must be non-negative.", AzoaErrorCodes.InvalidRequest);

        var subProduct = await store.GetSubProductAsync(subProductId, ct);
        var caps = CommerceSubProductService.ReadCapabilities(subProduct);

        if (!IsValidReturnUrl(request.SuccessUrl, caps.AllowedReturnOrigins, out var successUrlErr))
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode($"Invalid SuccessUrl: {successUrlErr}", AzoaErrorCodes.InvalidRequest);
        if (!IsValidReturnUrl(request.CancelUrl, caps.AllowedReturnOrigins, out var cancelUrlErr))
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode($"Invalid CancelUrl: {cancelUrlErr}", AzoaErrorCodes.InvalidRequest);

        var resolution = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!resolution.Resolved)
        {
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                resolution.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var ctx = resolution.Context!;
        long itemSubtotalMinor = 0;
        var lineAmounts = new long[request.Lines.Count];

        // GC5: broker bindings accept goods only; anything else requires counsel approval.
        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];
            if (!string.Equals(line.Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase))
                return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode("Only USD order lines are supported.", AzoaErrorCodes.InvalidRequest);

            var itemClass = string.IsNullOrWhiteSpace(line.ItemClass) ? "goods" : line.ItemClass.Trim();
            if (string.Equals(ctx.Mode, CommerceModes.Broker, StringComparison.Ordinal)
                && !string.Equals(itemClass, "goods", StringComparison.Ordinal))
            {
                return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                    $"Item class '{itemClass}' is not permitted on a broker binding; counsel approval is required.",
                    CounselApprovalRequiredCode);
            }
            if (line.Quantity <= 0 || line.UnitMinor < 0)
            {
                return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                    "Order line quantity must be positive and unit amount non-negative.",
                    AzoaErrorCodes.InvalidRequest);
            }

            try
            {
                var lineAmount = checked(line.UnitMinor * line.Quantity);
                lineAmounts[i] = lineAmount;
                itemSubtotalMinor = checked(itemSubtotalMinor + lineAmount);
            }
            catch (OverflowException)
            {
                return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                    "Order line or subtotal amount overflowed.",
                    AzoaErrorCodes.InvalidRequest);
            }
        }

        long totalMinor;
        try
        {
            totalMinor = checked(itemSubtotalMinor + request.ShippingMinor + request.TaxMinor);
        }
        catch (OverflowException)
        {
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                "Order total amount overflowed.",
                AzoaErrorCodes.InvalidRequest);
        }

        if (totalMinor <= 0 || totalMinor > MaxMoneyMinor)
        {
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                $"Order total must be between 1 and {MaxMoneyMinor} minor units.",
                AzoaErrorCodes.InvalidRequest);
        }

        if (request.AffiliateCommissionMinor is { } requestedAffComm && requestedAffComm > itemSubtotalMinor)
        {
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                "AffiliateCommissionMinor cannot exceed the item subtotal.",
                AzoaErrorCodes.InvalidRequest);
        }

        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, ctx.BindingId);
        var bindingKey = CommerceRecordIds.KeyOf(CommerceCredentialBinding.SchemaNameConst, canonicalBinding);
        var requestHash = ComputeRequestHash(subProductId, env, request);
        var checkoutLines = BuildCheckoutLines(request);

        var existingOrder = await store.FindOrderByRequestKeyAsync(subProductId, env, request.RequestKey.Trim(), ct);
        if (existingOrder is not null)
        {
            if (!string.Equals(existingOrder.RequestHash, requestHash, StringComparison.Ordinal))
            {
                return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                    "RequestKey was already used with a different order payload.",
                    AzoaErrorCodes.Conflict);
            }

            var existingClaim = await store.GetClaimByOrderAsync(existingOrder.Id, ct);
            var existingOrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, existingOrder.Id);
            if (existingClaim is null)
            {
                return AZOAResult<CreateCommerceOrderResponse>.Success(new CreateCommerceOrderResponse(
                    existingOrderId,
                    string.Empty,
                    null,
                    null,
                    existingOrder.Status));
            }

            var existingClaimKey = CommerceRecordIds.KeyOf(CommercePaymentClaim.SchemaNameConst, existingClaim.Id);
            var existingClaimId = CommerceRecordIds.Canonical(CommercePaymentClaim.SchemaNameConst, existingClaimKey);

            // HIGH-5: replay checkout session creation when claim is still 'claimed'.
            if (string.Equals(existingClaim.Status, "claimed", StringComparison.Ordinal))
            {
                var replayLines = await store.ListOrderLinesAsync(existingOrder.Id, ct);
                var replayAffiliateId = replayLines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.AttributedPayeeId))?.AttributedPayeeId;
                var replayReq = BuildCheckoutSessionRequest(
                    subProductId, existingOrderId, existingClaimId, existingClaimKey, existingClaim.CreationToken,
                    checkoutLines, request, caps.StatementDescriptorSuffix, replayAffiliateId);
                var replayCall = await stripeClient.CreateCheckoutSessionAsync(ctx, replayReq, ct);
                if (!replayCall.Succeeded || replayCall.Outcome?.Value is null)
                {
                    var reason = replayCall.Refusal?.Message ?? replayCall.Outcome?.Detail.Code ?? "checkout_session_failed";
                    return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                        $"Checkout session creation did not complete: {reason}",
                        AzoaErrorCodes.DependencyUnavailable,
                        new CreateCommerceOrderResponse(existingOrderId, existingClaimId, null, null, "claimed"));
                }

                var replayedSession = replayCall.Outcome.Value;
                await store.UpdatePaymentClaimAsync(existingClaimKey, "created", replayedSession.Id, replayedSession.PaymentIntentId, ct);
                return AZOAResult<CreateCommerceOrderResponse>.Success(new CreateCommerceOrderResponse(
                    existingOrderId,
                    existingClaimId,
                    replayedSession.Id,
                    replayedSession.Url,
                    "created"));
            }

            // HIGH-5: re-fetch checkout session to return CheckoutUrl on idempotent replay.
            string? checkoutUrl = null;
            if (!string.IsNullOrWhiteSpace(existingClaim.StripeCheckoutSessionId))
            {
                var fetchCall = await stripeClient.GetCheckoutSessionAsync(ctx, existingClaim.StripeCheckoutSessionId, ct);
                if (fetchCall.Succeeded && fetchCall.Outcome?.Value is not null)
                    checkoutUrl = fetchCall.Outcome.Value.Url;
            }

            return AZOAResult<CreateCommerceOrderResponse>.Success(new CreateCommerceOrderResponse(
                existingOrderId,
                existingClaimId,
                existingClaim.StripeCheckoutSessionId,
                checkoutUrl,
                existingClaim.Status));
        }

        // Resolve and validate seller payees by PayeeId OR deterministic (bindingId, PayeeSubject, "seller").
        var resolvedSellerPayeeIds = new string?[request.Lines.Count];
        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];
            if (!string.IsNullOrWhiteSpace(line.PayeeId))
            {
                var payeeError = await ValidatePayeeAsync(line.PayeeId, subProductId, env, canonicalBinding, ct);
                if (payeeError is not null)
                    return payeeError;
                resolvedSellerPayeeIds[i] = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, line.PayeeId);
            }
            else if (!string.IsNullOrWhiteSpace(line.PayeeSubject))
            {
                var sellerPayee = await FindPayeeBySubjectAsync(bindingKey, canonicalBinding, subProductId, env, line.PayeeSubject.Trim(), "seller", ct);
                if (sellerPayee is null)
                {
                    return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                        $"Seller payee for subject '{line.PayeeSubject.Trim()}' was not found.",
                        AzoaErrorCodes.NotFound);
                }
                if (sellerPayee.Status is "invited" or "suspended" or "offboarded")
                {
                    return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                        $"Seller payee for subject '{line.PayeeSubject.Trim()}' cannot accept orders (status: {sellerPayee.Status}).",
                        AzoaErrorCodes.OperationNotAllowed);
                }
                resolvedSellerPayeeIds[i] = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, sellerPayee.Id);
            }
        }

        // Resolve affiliate payee: explicit AffiliatePayeeId fails closed; optional AffiliatePayeeSubject omits gracefully (M3).
        string? canonicalAffiliatePayeeId = null;
        if (!string.IsNullOrWhiteSpace(request.AffiliatePayeeId))
        {
            var affError = await ValidatePayeeAsync(request.AffiliatePayeeId, subProductId, env, canonicalBinding, ct);
            if (affError is not null)
                return affError;
            canonicalAffiliatePayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, request.AffiliatePayeeId);
        }
        else if (!string.IsNullOrWhiteSpace(request.AffiliatePayeeSubject))
        {
            var affPayee = await FindPayeeBySubjectAsync(bindingKey, canonicalBinding, subProductId, env, request.AffiliatePayeeSubject.Trim(), "affiliate", ct);
            if (affPayee is not null && affPayee.Status is not ("invited" or "suspended" or "offboarded"))
                canonicalAffiliatePayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, affPayee.Id);
        }

        var policy = await store.GetLatestPolicyAsync(subProductId, ct);
        var policyVersion = subProduct?.ActivePolicyVersion ?? policy?.PolicyVersion ?? 1;
        var now = _clock.GetUtcNow();

        var orderKey = CommerceHashChain.NewKey();
        var canonicalOrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderKey);

        var order = new CommerceOrder
        {
            Id = orderKey,
            SubProductId = subProductId,
            Environment = env,
            BindingId = canonicalBinding,
            RequestKey = request.RequestKey.Trim(),
            RequestHash = requestHash,
            PolicyVersion = policyVersion,
            BuyerUserId = string.IsNullOrWhiteSpace(request.BuyerUserId) ? null : request.BuyerUserId.Trim(),
            TotalMinor = totalMinor,
            Currency = "USD",
            Status = "open",
            Version = 0,
            CreatedAt = now,
        };
        await store.CreateOrderAsync(order, ct);

        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];
            await store.CreateOrderLineAsync(new CommerceOrderLine
            {
                Id = CommerceHashChain.NewKey(),
                OrderId = canonicalOrderId,
                LineNo = i + 1,
                SubProductId = subProductId,
                Environment = env,
                BindingId = canonicalBinding,
                ProductRef = line.ProductRef.Trim(),
                PayeeId = resolvedSellerPayeeIds[i] is { } spId ? CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, spId) : null,
                Quantity = line.Quantity,
                UnitMinor = line.UnitMinor,
                AmountMinor = lineAmounts[i],
                Currency = "USD",
                WorkId = string.IsNullOrWhiteSpace(line.WorkId) ? null : line.WorkId.Trim(),
                AttributedPayeeId = canonicalAffiliatePayeeId,
            }, ct);
        }

        // I1: claim BEFORE calling the provider.
        var claimKey = CommerceHashChain.NewKey();
        var creationToken = CommerceHashChain.NewKey();
        var canonicalClaimId = CommerceRecordIds.Canonical(CommercePaymentClaim.SchemaNameConst, claimKey);
        await store.CreatePaymentClaimAsync(new CommercePaymentClaim
        {
            Id = claimKey,
            OrderId = canonicalOrderId,
            SubProductId = subProductId,
            Environment = env,
            BindingId = canonicalBinding,
            StripeAccountId = ctx.StripeAccountId,
            CreationToken = creationToken,
            Status = "claimed",
            Version = 0,
            CreatedAt = now,
        }, ct);

        var sessionRequest = BuildCheckoutSessionRequest(
            subProductId, canonicalOrderId, canonicalClaimId, claimKey, creationToken,
            checkoutLines, request, caps.StatementDescriptorSuffix, canonicalAffiliatePayeeId);

        var call = await stripeClient.CreateCheckoutSessionAsync(ctx, sessionRequest, ct);
        if (!call.Succeeded || call.Outcome?.Value is null)
        {
            var reason = call.Refusal?.Message ?? call.Outcome?.Detail.Code ?? "checkout_session_failed";
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                $"Checkout session creation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable,
                new CreateCommerceOrderResponse(canonicalOrderId, canonicalClaimId, null, null, "claimed"));
        }

        var session = call.Outcome.Value;
        await store.UpdatePaymentClaimAsync(claimKey, "created", session.Id, session.PaymentIntentId, ct);

        return AZOAResult<CreateCommerceOrderResponse>.Success(new CreateCommerceOrderResponse(
            canonicalOrderId,
            canonicalClaimId,
            session.Id,
            session.Url,
            "created"));
    }

    public async Task<AZOAResult<CommerceOrderDetailResponse>> GetOrderAsync(
        string subProductId, string orderId, CancellationToken ct = default)
    {
        var order = await store.GetOrderAsync(orderId, ct);
        if (order is null || !string.Equals(order.SubProductId, subProductId, StringComparison.Ordinal))
            return AZOAResult<CommerceOrderDetailResponse>.FailureWithCode("Order not found.", AzoaErrorCodes.NotFound);

        var lines = await store.ListOrderLinesAsync(order.Id, ct);
        var claim = await store.GetClaimByOrderAsync(order.Id, ct);
        var payment = await store.FindPaymentByOrderAsync(order.Id, ct);
        var earnings = await store.ListEarningsByOrderAsync(order.Id, ct);
        var refunds = await store.ListRefundsByOrderAsync(order.Id, ct);

        return AZOAResult<CommerceOrderDetailResponse>.Success(
            new CommerceOrderDetailResponse(order, lines, claim, payment, earnings, refunds));
    }

    private async Task<CommercePayee?> FindPayeeBySubjectAsync(
        string bindingKey, string canonicalBinding, string subProductId, string env, string subject, string kind, CancellationToken ct)
    {
        var deterministicKey = CommercePayeeId.DeterministicPayeeKey(bindingKey, subject, kind);
        var direct = await store.GetPayeeAsync(deterministicKey, ct);
        if (direct is not null
            && string.Equals(direct.SubProductId, subProductId, StringComparison.Ordinal)
            && string.Equals(direct.Environment, env, StringComparison.Ordinal)
            && string.Equals(CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, direct.BindingId), canonicalBinding, StringComparison.Ordinal))
        {
            return direct;
        }

        var all = await store.ListPayeesBySubProductAsync(subProductId, ct);
        return all.FirstOrDefault(p =>
            string.Equals(p.Environment, env, StringComparison.Ordinal)
            && string.Equals(CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, p.BindingId), canonicalBinding, StringComparison.Ordinal)
            && string.Equals(p.Subject, subject, StringComparison.Ordinal)
            && string.Equals(p.Kind, kind, StringComparison.Ordinal));
    }

    private async Task<AZOAResult<CreateCommerceOrderResponse>?> ValidatePayeeAsync(
        string payeeId, string subProductId, string env, string canonicalBinding, CancellationToken ct)
    {
        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null)
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode($"Payee '{payeeId}' was not found.", AzoaErrorCodes.NotFound);

        var payeeBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, payee.BindingId);
        if (!string.Equals(payee.SubProductId, subProductId, StringComparison.Ordinal)
            || !string.Equals(payee.Environment, env, StringComparison.Ordinal)
            || !string.Equals(payeeBinding, canonicalBinding, StringComparison.Ordinal))
        {
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                $"Payee '{payeeId}' does not belong to this sub-product binding.",
                AzoaErrorCodes.Forbidden);
        }

        if (payee.Status is "invited" or "suspended" or "offboarded")
        {
            return AZOAResult<CreateCommerceOrderResponse>.FailureWithCode(
                $"Payee '{payeeId}' cannot accept orders (status: {payee.Status}).",
                AzoaErrorCodes.OperationNotAllowed);
        }

        return null;
    }

    private static List<CommerceCheckoutLineItem> BuildCheckoutLines(CreateCommerceOrderRequest request)
    {
        var checkoutLines = new List<CommerceCheckoutLineItem>(request.Lines.Count + 2);
        foreach (var line in request.Lines)
            checkoutLines.Add(new CommerceCheckoutLineItem(line.Name.Trim(), line.UnitMinor, line.Quantity, "usd"));
        if (request.ShippingMinor > 0)
            checkoutLines.Add(new CommerceCheckoutLineItem("Shipping", request.ShippingMinor, 1, "usd"));
        if (request.TaxMinor > 0)
            checkoutLines.Add(new CommerceCheckoutLineItem("Tax", request.TaxMinor, 1, "usd"));
        return checkoutLines;
    }

    private static CommerceCheckoutSessionRequest BuildCheckoutSessionRequest(
        string subProductId,
        string canonicalOrderId,
        string canonicalClaimId,
        string claimKey,
        string creationToken,
        IReadOnlyList<CommerceCheckoutLineItem> checkoutLines,
        CreateCommerceOrderRequest request,
        string? descriptorSuffix,
        string? canonicalAffiliatePayeeId)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.ShippingMinor > 0)
            metadata["shipping_minor"] = request.ShippingMinor.ToString(CultureInfo.InvariantCulture);
        if (request.TaxMinor > 0)
            metadata["tax_minor"] = request.TaxMinor.ToString(CultureInfo.InvariantCulture);
        if (canonicalAffiliatePayeeId is not null)
        {
            metadata["affiliate_payee_id"] = canonicalAffiliatePayeeId;
            if (request.AffiliateCommissionMinor is { } affComm && affComm > 0)
                metadata["affiliate_commission_minor"] = affComm.ToString(CultureInfo.InvariantCulture);
        }

        var suffix = descriptorSuffix;
        if (suffix is not null && suffix.Length > 10)
            suffix = suffix[..10];

        return new CommerceCheckoutSessionRequest(
            SubProductId: subProductId,
            OrderId: canonicalOrderId,
            ClaimId: canonicalClaimId,
            Currency: "usd",
            LineItems: checkoutLines,
            SuccessUrl: request.SuccessUrl.Trim(),
            CancelUrl: request.CancelUrl.Trim(),
            ClientReferenceId: canonicalOrderId,
            TransferGroup: $"order:{canonicalOrderId}",
            StatementDescriptorSuffix: suffix,
            CustomerEmail: request.CustomerEmail,
            ExpiresAt: null,
            IdempotencyKey: $"azoa-cx-chk-{claimKey}-{creationToken}",
            Metadata: metadata.Count > 0 ? metadata : null);
    }

    private static bool IsValidReturnUrl(string? rawUrl, IReadOnlyList<string>? allowedOrigins, out string error)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "URL is required.";
            return false;
        }
        if (!CommerceSubProductService.TryNormalizeOrigin(rawUrl.Trim(), out var origin))
        {
            error = "URL must be a well-formed HTTPS (or loopback HTTP) absolute URL without credentials or fragments.";
            return false;
        }
        if (allowedOrigins is { Count: > 0 }
            && !allowedOrigins.Any(a => string.Equals(a, origin, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Origin '{origin}' is not in the sub-product's allowedReturnOrigins.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static string ComputeRequestHash(string subProductId, string env, CreateCommerceOrderRequest request)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            subProductId,
            env,
            requestKey = request.RequestKey.Trim(),
            currency = request.Currency.Trim().ToUpperInvariant(),
            shippingMinor = request.ShippingMinor,
            taxMinor = request.TaxMinor,
            successUrl = request.SuccessUrl.Trim(),
            cancelUrl = request.CancelUrl.Trim(),
            buyerUserId = request.BuyerUserId?.Trim(),
            customerEmail = request.CustomerEmail?.Trim(),
            affiliatePayeeId = request.AffiliatePayeeId?.Trim(),
            affiliatePayeeSubject = request.AffiliatePayeeSubject?.Trim(),
            affiliateCommissionMinor = request.AffiliateCommissionMinor,
            lines = request.Lines.Select(l => new
            {
                productRef = l.ProductRef.Trim(),
                name = l.Name.Trim(),
                unitMinor = l.UnitMinor,
                quantity = l.Quantity,
                currency = l.Currency.Trim().ToUpperInvariant(),
                payeeId = l.PayeeId?.Trim(),
                payeeSubject = l.PayeeSubject?.Trim(),
                itemClass = string.IsNullOrWhiteSpace(l.ItemClass) ? "goods" : l.ItemClass.Trim(),
                workId = l.WorkId?.Trim(),
            }).ToArray(),
        });
        return CommerceHashChain.HashPayload(canonical);
    }
}
