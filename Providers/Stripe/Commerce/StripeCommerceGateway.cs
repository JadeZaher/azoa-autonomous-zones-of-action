// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using AZOA.WebAPI.Providers.Fiat;

namespace AZOA.WebAPI.Providers.Stripe.Commerce;

/// <summary>Commerce Stripe adapter; see <c>Providers/Stripe/Commerce/AGENTS.md</c>.</summary>
public sealed class StripeCommerceGateway(IHttpClientFactory httpClientFactory, ILogger<StripeCommerceGateway> logger)
    : IStripeCommerceGateway
{
    private const int MaxStatementDescriptorSuffixLength = 10;

    private static readonly HashSet<string> ReservedCheckoutMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "azoa_rail",
        "azoa_tenant",
        "azoa_order_id",
        "azoa_claim_id",
    };

    private static readonly HashSet<string> ReservedRefundMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "azoa_rail",
        "azoa_order_id",
        "azoa_refund_id",
    };

    private static readonly HashSet<string> ReservedSubscriptionMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "azoa_rail",
        "azoa_tenant",
        "azoa_subscription_intent_id",
        "azoa_external_ref",
    };

    private static readonly HashSet<string> ReservedHoldMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "azoa_rail",
        "azoa_tenant",
        "azoa_external_ref",
    };

    private static readonly HashSet<string> StripeCancellationReasons = new(StringComparer.Ordinal)
    {
        "duplicate",
        "fraudulent",
        "requested_by_customer",
        "abandoned",
    };

    public Task<StripeCommerceOutcome<StripeConnectedAccount>> CreateConnectedAccountAsync(
        StripeCredentials credentials, CommerceAccountRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>(StripeConnectedAccountShape.CommerceFields)
        {
            new("country", string.IsNullOrWhiteSpace(request.Country) ? "US" : request.Country.Trim().ToUpperInvariant()),
            new("metadata[azoa_user_id]", request.SubjectId),
            new("metadata[azoa_payout_claim]", request.ClaimId),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/accounts", form, request.IdempotencyKey,
            "create connected account", StripeConnectGateway.ParseConnectedAccount, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<StripeConnectedAccount>> GetConnectedAccountAsync(
        StripeCredentials credentials, string accountId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/accounts/" + Uri.EscapeDataString(accountId.Trim()), null, null,
            "read connected account", StripeConnectGateway.ParseConnectedAccount, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<StripeAccountLink>> CreateAccountLinkAsync(
        StripeCredentials credentials, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default)
        // No idempotency key: a link is a short-lived credential and each request must get a fresh one.
        => SendAsync(credentials, HttpMethod.Post, "/v1/account_links", new KeyValuePair<string, string>[]
            {
                new("account", accountId.Trim()), new("refresh_url", refreshUrl), new("return_url", returnUrl), new("type", "account_onboarding"),
            }, null, "create account link", StripeConnectGateway.ParseAccountLink, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<StripeTransfer>> CreateTransferAsync(
        StripeCredentials credentials, CommerceTransferRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>
        {
            new("amount", request.AmountMinorUnits.ToString(CultureInfo.InvariantCulture)),
            new("currency", request.Currency.ToLowerInvariant()),
            new("destination", request.ConnectedAccountId.Trim()),
            new("metadata[azoa_intent_id]", request.IntentId),
            new("transfer_group", request.TransferGroup),
        };
        if (!string.IsNullOrWhiteSpace(request.SourceTransaction))
            form.Add(new("source_transaction", request.SourceTransaction.Trim()));
        return SendAsync(credentials, HttpMethod.Post, "/v1/transfers", form, request.IdempotencyKey,
            "create transfer", StripeConnectGateway.ParseTransfer, StripeRefusalReason.PlatformBalanceInsufficient, ct);
    }

    public Task<StripeCommerceOutcome<StripeTransfer>> GetTransferAsync(
        StripeCredentials credentials, string transferId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/transfers/" + Uri.EscapeDataString(transferId.Trim()), null, null,
            "read transfer", StripeConnectGateway.ParseTransfer, StripeRefusalReason.PlatformBalanceInsufficient, ct);

    public Task<StripeCommerceOutcome<StripeTransferList>> ListTransfersByGroupAsync(
        StripeCredentials credentials, string transferGroup, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/transfers?limit=100&transfer_group=" + Uri.EscapeDataString(transferGroup.Trim()),
            null, null, "list transfers", StripeConnectGateway.ParseTransferList, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<StripeTransferReversal>> ReverseTransferAsync(
        StripeCredentials credentials, CommerceReversalRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new KeyValuePair<string, string>[]
        {
            new("amount", request.AmountMinorUnits.ToString(CultureInfo.InvariantCulture)),
            new("metadata[azoa_intent_id]", request.IntentId),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/transfers/" + Uri.EscapeDataString(request.TransferId) + "/reversals", form,
            request.IdempotencyKey, "reverse transfer", StripeTransferReversal.Parse, StripeRefusalReason.ConnectedBalanceInsufficient, ct);
    }

    public Task<StripeCommerceOutcome<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(
        StripeCredentials credentials, CommerceCheckoutSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var defaultCurrency = request.Currency.Trim().ToLowerInvariant();
        var form = new List<KeyValuePair<string, string>>
        {
            new("mode", "payment"),
            new("payment_method_types[0]", "card"),
            new("success_url", request.SuccessUrl),
            new("cancel_url", request.CancelUrl),
            new("client_reference_id", request.ClientReferenceId),
        };

        for (var i = 0; i < request.LineItems.Count; i++)
        {
            var item = request.LineItems[i];
            var itemCurrency = string.IsNullOrWhiteSpace(item.Currency)
                ? defaultCurrency
                : item.Currency.Trim().ToLowerInvariant();
            form.Add(new($"line_items[{i}][price_data][currency]", itemCurrency));
            form.Add(new($"line_items[{i}][price_data][unit_amount]", item.UnitAmountMinor.ToString(CultureInfo.InvariantCulture)));
            form.Add(new($"line_items[{i}][price_data][product_data][name]", item.Name));
            form.Add(new($"line_items[{i}][quantity]", item.Quantity.ToString(CultureInfo.InvariantCulture)));
        }

        if (request.ExpiresAt is { } expiresAt)
            form.Add(new("expires_at", expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(request.CustomerEmail))
            form.Add(new("customer_email", request.CustomerEmail.Trim()));

        form.Add(new("metadata[azoa_rail]", "goods"));
        form.Add(new("metadata[azoa_tenant]", request.SubProductId));
        form.Add(new("metadata[azoa_order_id]", request.OrderId));
        if (!string.IsNullOrWhiteSpace(request.ClaimId))
            form.Add(new("metadata[azoa_claim_id]", request.ClaimId));

        form.Add(new("payment_intent_data[transfer_group]", request.TransferGroup));
        if (!string.IsNullOrWhiteSpace(request.StatementDescriptorSuffix))
        {
            var suffix = request.StatementDescriptorSuffix.Trim();
            if (suffix.Length > MaxStatementDescriptorSuffixLength)
                suffix = suffix[..MaxStatementDescriptorSuffixLength];
            form.Add(new("payment_intent_data[statement_descriptor_suffix]", suffix));
        }

        form.Add(new("payment_intent_data[metadata][azoa_rail]", "goods"));
        form.Add(new("payment_intent_data[metadata][azoa_tenant]", request.SubProductId));
        form.Add(new("payment_intent_data[metadata][azoa_order_id]", request.OrderId));
        if (!string.IsNullOrWhiteSpace(request.ClaimId))
            form.Add(new("payment_intent_data[metadata][azoa_claim_id]", request.ClaimId));

        if (request.Metadata is not null)
        {
            foreach (var pair in request.Metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (ReservedCheckoutMetadataKeys.Contains(pair.Key))
                    continue;
                form.Add(new($"metadata[{pair.Key}]", pair.Value));
                form.Add(new($"payment_intent_data[metadata][{pair.Key}]", pair.Value));
            }
        }

        return SendAsync(credentials, HttpMethod.Post, "/v1/checkout/sessions", form, request.IdempotencyKey,
            "create checkout session", ParseCheckoutSession, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(
        StripeCredentials credentials, string sessionId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/checkout/sessions/" + Uri.EscapeDataString(sessionId.Trim()), null, null,
            "read checkout session", ParseCheckoutSession, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<CommercePaymentIntentResult>> GetPaymentIntentAsync(
        StripeCredentials credentials, string paymentIntentId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/payment_intents/" + Uri.EscapeDataString(paymentIntentId.Trim()), null, null,
            "read payment intent", ParsePaymentIntent, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<CommerceRefundResult>> CreateRefundAsync(
        StripeCredentials credentials, CommerceRefundRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>
        {
            new("payment_intent", request.PaymentIntentId.Trim()),
            new("amount", request.AmountMinor.ToString(CultureInfo.InvariantCulture)),
            new("metadata[azoa_rail]", "goods"),
            new("metadata[azoa_order_id]", request.OrderId),
            new("metadata[azoa_refund_id]", request.RefundId),
        };
        if (request.Metadata is not null)
        {
            foreach (var pair in request.Metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (ReservedRefundMetadataKeys.Contains(pair.Key))
                    continue;
                form.Add(new($"metadata[{pair.Key}]", pair.Value));
            }
        }

        return SendAsync(credentials, HttpMethod.Post, "/v1/refunds", form, request.IdempotencyKey,
            "create refund", ParseRefund, StripeRefusalReason.PlatformBalanceInsufficient, ct);
    }

    public Task<StripeCommerceOutcome<CommerceRefundList>> ListRefundsByPaymentIntentAsync(
        StripeCredentials credentials, string paymentIntentId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/refunds?limit=100&payment_intent=" + Uri.EscapeDataString(paymentIntentId.Trim()),
            null, null, "list refunds", ParseRefundList, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<CommerceStripeBalance>> GetBalanceAsync(
        StripeCredentials credentials, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/balance", null, null,
            "read balance", ParseBalance, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(
        StripeCredentials credentials, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/account", null, null,
            "read platform account", ParseAccountDiagnostics, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(
        StripeCredentials credentials, string accountId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/accounts/" + Uri.EscapeDataString(accountId.Trim()), null, null,
            "read connected account diagnostics", ParseAccountDiagnostics, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<CommerceCustomerResult>> CreateCustomerAsync(
        StripeCredentials credentials, CommerceCustomerRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>
        {
            new("email", request.Email.Trim()),
            new("metadata[azoa_rail]", "goods"),
            new("metadata[azoa_tenant]", request.SubProductId),
            new("metadata[azoa_external_customer_id]", request.ExternalCustomerId.Trim()),
        };
        if (!string.IsNullOrWhiteSpace(request.Name))
            form.Add(new("name", request.Name.Trim()));
        if (request.Metadata is not null)
        {
            foreach (var pair in request.Metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (pair.Key.StartsWith("azoa_", StringComparison.OrdinalIgnoreCase))
                    continue;
                form.Add(new($"metadata[{pair.Key}]", pair.Value));
            }
        }

        return SendAsync(credentials, HttpMethod.Post, "/v1/customers", form, request.IdempotencyKey,
            "create customer", ParseCustomer, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceSubscriptionCheckoutSessionResult>> CreateSubscriptionCheckoutSessionAsync(
        StripeCredentials credentials, CommerceSubscriptionCheckoutSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var currency = request.Currency.Trim().ToLowerInvariant();
        var form = new List<KeyValuePair<string, string>>
        {
            new("mode", "subscription"),
            new("payment_method_types[0]", "card"),
            new("customer", request.StripeCustomerId.Trim()),
            new("success_url", request.SuccessUrl),
            new("cancel_url", request.CancelUrl),
            new("client_reference_id", request.ExternalReferenceId.Trim()),
            new("line_items[0][price_data][currency]", currency),
            new("line_items[0][price_data][unit_amount]", request.UnitAmountMinor.ToString(CultureInfo.InvariantCulture)),
            new("line_items[0][price_data][recurring][interval]", "month"),
            new("line_items[0][price_data][product_data][name]", request.ProductName.Trim()),
            new("line_items[0][quantity]", "1"),
            new("metadata[azoa_rail]", "goods"),
            new("metadata[azoa_tenant]", request.SubProductId),
            new("metadata[azoa_subscription_intent_id]", request.SubscriptionIntentId),
            new("metadata[azoa_external_ref]", request.ExternalReferenceId.Trim()),
            new("subscription_data[metadata][azoa_rail]", "goods"),
            new("subscription_data[metadata][azoa_tenant]", request.SubProductId),
            new("subscription_data[metadata][azoa_subscription_intent_id]", request.SubscriptionIntentId),
            new("subscription_data[metadata][azoa_external_ref]", request.ExternalReferenceId.Trim()),
        };

        if (!string.IsNullOrWhiteSpace(request.ConnectedAccountId))
        {
            form.Add(new("subscription_data[transfer_data][destination]", request.ConnectedAccountId.Trim()));
            if (request.ApplicationFeeBps is > 0)
            {
                var feePercent = request.ApplicationFeeBps.Value / 100m;
                form.Add(new("subscription_data[application_fee_percent]", feePercent.ToString("0.##", CultureInfo.InvariantCulture)));
            }
        }

        if (request.Metadata is not null)
        {
            foreach (var pair in request.Metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (ReservedSubscriptionMetadataKeys.Contains(pair.Key))
                    continue;
                form.Add(new($"metadata[{pair.Key}]", pair.Value));
                form.Add(new($"subscription_data[metadata][{pair.Key}]", pair.Value));
            }
        }

        return SendAsync(credentials, HttpMethod.Post, "/v1/checkout/sessions", form, request.IdempotencyKey,
            "create subscription checkout session", ParseSubscriptionCheckoutSession, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceSubscriptionResult>> GetSubscriptionAsync(
        StripeCredentials credentials, string subscriptionId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/subscriptions/" + Uri.EscapeDataString(subscriptionId.Trim()), null, null,
            "read subscription", ParseSubscription, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<CommerceSubscriptionResult>> CancelSubscriptionAsync(
        StripeCredentials credentials, CommerceCancelSubscriptionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = "/v1/subscriptions/" + Uri.EscapeDataString(request.SubscriptionId.Trim());
        if (request.AtPeriodEnd)
        {
            var form = new KeyValuePair<string, string>[]
            {
                new("cancel_at_period_end", "true"),
            };
            return SendAsync(credentials, HttpMethod.Post, path, form, null,
                "cancel subscription at period end", ParseSubscription, StripeRefusalReason.Rejected, ct);
        }

        return SendAsync(credentials, HttpMethod.Delete, path, null, null,
            "cancel subscription immediately", ParseSubscription, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommercePriceResult>> CreateRecurringPriceAsync(
        StripeCredentials credentials, CommerceCreateRecurringPriceRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new KeyValuePair<string, string>[]
        {
            new("currency", request.Currency.Trim().ToLowerInvariant()),
            new("unit_amount", request.UnitAmountMinor.ToString(CultureInfo.InvariantCulture)),
            new("recurring[interval]", "month"),
            new("product_data[name]", request.ProductName.Trim()),
            new("metadata[azoa_rail]", "goods"),
            new("metadata[azoa_tenant]", request.SubProductId),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/prices", form, null,
            "create recurring price", ParsePrice, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceSubscriptionResult>> UpdateSubscriptionPriceAsync(
        StripeCredentials credentials, CommerceUpdateSubscriptionPriceRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new KeyValuePair<string, string>[]
        {
            new("items[0][id]", request.SubscriptionItemId.Trim()),
            new("items[0][price]", request.NewPriceId.Trim()),
            new("proration_behavior", request.ProrationBehavior.Trim()),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/subscriptions/" + Uri.EscapeDataString(request.SubscriptionId.Trim()),
            form, null, "update subscription price", ParseSubscription, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceBillingPortalSessionResult>> CreateBillingPortalSessionAsync(
        StripeCredentials credentials, CommerceBillingPortalSessionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new KeyValuePair<string, string>[]
        {
            new("customer", request.StripeCustomerId.Trim()),
            new("return_url", request.ReturnUrl.Trim()),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/billing_portal/sessions", form, null,
            "create billing portal session", ParseBillingPortalSession, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceHoldPaymentIntentResult>> CreateHoldPaymentIntentAsync(
        StripeCredentials credentials, CommerceCreateHoldPaymentIntentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>
        {
            new("amount", request.AmountMinor.ToString(CultureInfo.InvariantCulture)),
            new("currency", request.Currency.Trim().ToLowerInvariant()),
            new("capture_method", "manual"),
            new("payment_method_types[0]", "card"),
            new("receipt_email", request.CustomerEmail.Trim()),
            new("metadata[azoa_rail]", "goods"),
            new("metadata[azoa_tenant]", request.SubProductId),
            new("metadata[azoa_external_ref]", request.ExternalReferenceId.Trim()),
        };
        if (!string.IsNullOrWhiteSpace(request.StripeCustomerId))
            form.Add(new("customer", request.StripeCustomerId.Trim()));
        if (!string.IsNullOrWhiteSpace(request.Description))
            form.Add(new("description", request.Description.Trim()));
        if (!string.IsNullOrWhiteSpace(request.ConnectedAccountId))
        {
            form.Add(new("transfer_data[destination]", request.ConnectedAccountId.Trim()));
            if (request.ApplicationFeeAmountMinor is > 0)
                form.Add(new("application_fee_amount", request.ApplicationFeeAmountMinor.Value.ToString(CultureInfo.InvariantCulture)));
        }
        if (request.Metadata is not null)
        {
            foreach (var pair in request.Metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (ReservedHoldMetadataKeys.Contains(pair.Key))
                    continue;
                form.Add(new($"metadata[{pair.Key}]", pair.Value));
            }
        }

        return SendAsync(credentials, HttpMethod.Post, "/v1/payment_intents", form, request.IdempotencyKey,
            "create manual-capture payment intent", ParseHoldPaymentIntent, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceHoldPaymentIntentResult>> CapturePaymentIntentAsync(
        StripeCredentials credentials, CommerceCapturePaymentIntentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>();
        if (request.AmountToCaptureMinor is { } amount)
            form.Add(new("amount_to_capture", amount.ToString(CultureInfo.InvariantCulture)));
        return SendAsync(credentials, HttpMethod.Post,
            "/v1/payment_intents/" + Uri.EscapeDataString(request.PaymentIntentId.Trim()) + "/capture",
            form, request.IdempotencyKey, "capture payment intent", ParseHoldPaymentIntent, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<CommerceHoldPaymentIntentResult>> CancelPaymentIntentAsync(
        StripeCredentials credentials, CommerceCancelPaymentIntentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>();
        if (!string.IsNullOrWhiteSpace(request.CancellationReason))
        {
            var normalized = request.CancellationReason.Trim().ToLowerInvariant();
            var stripeReason = StripeCancellationReasons.Contains(normalized) ? normalized : "requested_by_customer";
            form.Add(new("cancellation_reason", stripeReason));
        }

        return SendAsync(credentials, HttpMethod.Post,
            "/v1/payment_intents/" + Uri.EscapeDataString(request.PaymentIntentId.Trim()) + "/cancel",
            form, request.IdempotencyKey, "cancel payment intent", ParseHoldPaymentIntent, StripeRefusalReason.Rejected, ct);
    }

    /// <summary>
    /// Definite vs ambiguous (AGENTS.md section outcome-classification): only a 4xx other than 408/409/429 is final.
    /// Anything that leaves open whether Stripe applied the request (5xx, 408, 409, 429, idempotency_error) is ambiguous.
    /// </summary>
    public static StripeCommerceOutcome<T> Classify<T>(
        int status, string body, StripeRefusalReason insufficientBalanceMeans, string? responseAccountId = null) where T : class
    {
        var detail = StripeErrorDetail.Read(body);
        if (status >= 500)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.ServerError, detail, status, responseAccountId);
        if (status == 408)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.Timeout, detail, status, responseAccountId);
        if (status == 409)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.KeyInFlight, detail, status, responseAccountId);
        if (status == 429)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.RateLimited, detail, status, responseAccountId);
        if (detail.Type == "idempotency_error")
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.IdempotencyConflict, detail, status, responseAccountId);
        if (detail.Code is "balance_insufficient" or "insufficient_funds")
            return StripeCommerceOutcome<T>.Refused(insufficientBalanceMeans, detail, status, responseAccountId);
        return StripeCommerceOutcome<T>.Refused(status == 404 ? StripeRefusalReason.NotFound : StripeRefusalReason.Rejected, detail, status, responseAccountId);
    }

    public static CommerceCheckoutSessionResult? ParseCheckoutSession(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new CommerceCheckoutSessionResult(
            Id: id,
            Url: ReadString(root, "url"),
            PaymentIntentId: ReadStringOrObjectId(root, "payment_intent"),
            Status: ReadString(root, "status") ?? string.Empty,
            PaymentStatus: ReadString(root, "payment_status") ?? string.Empty,
            AmountTotalMinor: ReadInt64(root, "amount_total"),
            Currency: ReadString(root, "currency"),
            CustomerEmail: ReadString(root, "customer_email"),
            Livemode: ReadBool(root, "livemode"),
            ClientReferenceId: ReadString(root, "client_reference_id"),
            Metadata: ReadStringMap(root, "metadata"));
    }

    public static CommercePaymentIntentResult? ParsePaymentIntent(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new CommercePaymentIntentResult(
            Id: id,
            AmountMinor: ReadInt64(root, "amount") ?? 0L,
            AmountReceivedMinor: ReadInt64(root, "amount_received") ?? 0L,
            Currency: ReadString(root, "currency") ?? string.Empty,
            Status: ReadString(root, "status") ?? string.Empty,
            LatestChargeId: ReadStringOrObjectId(root, "latest_charge"),
            TransferGroup: ReadString(root, "transfer_group"),
            Livemode: ReadBool(root, "livemode"),
            Metadata: ReadStringMap(root, "metadata"));
    }

    public static CommerceRefundResult? ParseRefund(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new CommerceRefundResult(
            Id: id,
            PaymentIntentId: ReadStringOrObjectId(root, "payment_intent") ?? string.Empty,
            AmountMinor: ReadInt64(root, "amount") ?? 0L,
            Currency: ReadString(root, "currency") ?? string.Empty,
            Status: ReadString(root, "status") ?? string.Empty,
            Livemode: ReadNullableBool(root, "livemode"),
            Metadata: ReadStringMap(root, "metadata"));
    }

    public static CommerceRefundList? ParseRefundList(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("has_more", out var hasMore)
            || hasMore.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;

        var refunds = new List<CommerceRefundResult>();
        foreach (var item in data.EnumerateArray())
        {
            if (ParseRefund(item.GetRawText()) is { } parsed)
                refunds.Add(parsed);
        }

        return new CommerceRefundList(refunds, hasMore.GetBoolean());
    }

    public static CommerceStripeBalance? ParseBalance(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        if (!root.TryGetProperty("available", out var available) || available.ValueKind != JsonValueKind.Array)
            return null;

        return new CommerceStripeBalance(
            Available: ReadBalanceEntries(available),
            Pending: root.TryGetProperty("pending", out var pending) && pending.ValueKind == JsonValueKind.Array
                ? ReadBalanceEntries(pending)
                : [],
            Livemode: ReadBool(root, "livemode"));
    }

    /// <summary>Parses platform or connected account diagnostics from <c>/v1/account</c> or <c>/v1/accounts/{id}</c>.</summary>
    public static CommercePlatformAccountDiagnostics? ParseAccountDiagnostics(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        string? controllerType = null;
        if (root.TryGetProperty("controller", out var controller) && controller.ValueKind == JsonValueKind.Object)
            controllerType = ReadString(controller, "type");

        string? disabledReason = null;
        var currentlyDue = new List<string>();
        if (root.TryGetProperty("requirements", out var requirements) && requirements.ValueKind == JsonValueKind.Object)
        {
            disabledReason = ReadString(requirements, "disabled_reason");
            if (requirements.TryGetProperty("currently_due", out var due) && due.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in due.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } value)
                        currentlyDue.Add(value);
                }
            }
        }

        return new CommercePlatformAccountDiagnostics(
            Id: id,
            Country: ReadString(root, "country"),
            ChargesEnabled: ReadBool(root, "charges_enabled"),
            PayoutsEnabled: ReadBool(root, "payouts_enabled"),
            DetailsSubmitted: ReadBool(root, "details_submitted"),
            Capabilities: ReadStringMap(root, "capabilities"),
            ControllerType: controllerType,
            DisabledReason: disabledReason,
            CurrentlyDue: currentlyDue,
            Livemode: ReadNullableBool(root, "livemode"));
    }

    public static CommerceCustomerResult? ParseCustomer(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new CommerceCustomerResult(
            Id: id,
            Email: ReadString(root, "email"),
            Name: ReadString(root, "name"),
            Livemode: ReadBool(root, "livemode"),
            Metadata: ReadStringMap(root, "metadata"));
    }

    public static CommerceSubscriptionCheckoutSessionResult? ParseSubscriptionCheckoutSession(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new CommerceSubscriptionCheckoutSessionResult(
            Id: id,
            Url: ReadString(root, "url"),
            CustomerId: ReadStringOrObjectId(root, "customer"),
            SubscriptionId: ReadStringOrObjectId(root, "subscription"),
            Status: ReadString(root, "status") ?? string.Empty,
            PaymentStatus: ReadString(root, "payment_status") ?? string.Empty,
            Livemode: ReadBool(root, "livemode"),
            Metadata: ReadStringMap(root, "metadata"));
    }

    public static CommerceSubscriptionResult? ParseSubscription(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var items = new List<CommerceSubscriptionItemResult>();
        if (root.TryGetProperty("items", out var itemsObj)
            && itemsObj.ValueKind == JsonValueKind.Object
            && itemsObj.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var itemId = ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(itemId))
                    continue;
                string? priceId = null;
                string? productId = null;
                if (item.TryGetProperty("price", out var priceEl))
                {
                    if (priceEl.ValueKind == JsonValueKind.String)
                        priceId = priceEl.GetString();
                    else if (priceEl.ValueKind == JsonValueKind.Object)
                    {
                        priceId = ReadString(priceEl, "id");
                        productId = ReadStringOrObjectId(priceEl, "product");
                    }
                }

                items.Add(new CommerceSubscriptionItemResult(itemId, priceId, productId));
            }
        }

        var periodEndUnix = ReadInt64(root, "current_period_end");
        return new CommerceSubscriptionResult(
            Id: id,
            Status: ReadString(root, "status") ?? string.Empty,
            CancelAtPeriodEnd: ReadBool(root, "cancel_at_period_end"),
            CurrentPeriodEnd: periodEndUnix is > 0 ? DateTimeOffset.FromUnixTimeSeconds(periodEndUnix.Value) : null,
            Items: items,
            Livemode: ReadBool(root, "livemode"),
            Metadata: ReadStringMap(root, "metadata"));
    }

    public static CommercePriceResult? ParsePrice(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new CommercePriceResult(
            Id: id,
            ProductId: ReadStringOrObjectId(root, "product"),
            UnitAmountMinor: ReadInt64(root, "unit_amount") ?? 0L,
            Currency: ReadString(root, "currency") ?? string.Empty,
            Livemode: ReadBool(root, "livemode"));
    }

    public static CommerceBillingPortalSessionResult? ParseBillingPortalSession(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        var url = ReadString(root, "url");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url))
            return null;

        return new CommerceBillingPortalSessionResult(
            Id: id,
            Url: url,
            Livemode: ReadBool(root, "livemode"));
    }

    public static CommerceHoldPaymentIntentResult? ParseHoldPaymentIntent(string json)
    {
        using var document = TryParseObject(json);
        if (document is null)
            return null;
        var root = document.RootElement;
        var id = ReadString(root, "id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var createdUnix = ReadInt64(root, "created");
        return new CommerceHoldPaymentIntentResult(
            Id: id,
            ClientSecret: ReadString(root, "client_secret"),
            AmountMinor: ReadInt64(root, "amount") ?? 0L,
            AmountCapturableMinor: ReadInt64(root, "amount_capturable") ?? 0L,
            AmountReceivedMinor: ReadInt64(root, "amount_received") ?? 0L,
            Currency: ReadString(root, "currency") ?? string.Empty,
            Status: ReadString(root, "status") ?? string.Empty,
            CreatedAtUtc: createdUnix is > 0 ? DateTimeOffset.FromUnixTimeSeconds(createdUnix.Value) : null,
            Livemode: ReadBool(root, "livemode"),
            Metadata: ReadStringMap(root, "metadata"));
    }

    private async Task<StripeCommerceOutcome<T>> SendAsync<T>(
        StripeCredentials credentials, HttpMethod method, string path, IReadOnlyCollection<KeyValuePair<string, string>>? form,
        string? idempotencyKey, string attemptedAction, Func<string, T?> parse, StripeRefusalReason insufficientBalanceMeans,
        CancellationToken ct) where T : class
    {
        // Every create is brand-stamped at this one chokepoint (StripeBrandStamp); the stamp is deterministic, so a replay sends identical bytes.
        form = StripeBrandStamp.Apply(method, path, form, credentials.StampBrand);
        try
        {
            using var message = new HttpRequestMessage(method, credentials.ApiBaseUrl.TrimEnd('/') + path);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.SecretKey);
            message.Headers.TryAddWithoutValidation("Stripe-Version", StripeGateway.ApiVersion);
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
                message.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            if (form is not null)
                message.Content = new FormUrlEncodedContent(form);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutSource.CancelAfter(credentials.Timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(30) : credentials.Timeout);

            using var response = await httpClientFactory.CreateClient(StripeGateway.HttpClientName).SendAsync(message, timeoutSource.Token);
            var body = await response.Content.ReadAsStringAsync(timeoutSource.Token);
            var statusCode = (int)response.StatusCode;
            var headerAccountId = response.Headers.TryGetValues("Stripe-Account", out var accountValues)
                ? accountValues.FirstOrDefault()
                : null;
            var responseAccountId = !string.IsNullOrWhiteSpace(headerAccountId)
                ? headerAccountId
                : response.IsSuccessStatusCode && IsAccountEndpoint(path)
                    ? ReadAccountIdFromBody(body)
                    : null;

            if (!response.IsSuccessStatusCode)
            {
                var refused = Classify<T>(statusCode, body, insufficientBalanceMeans, responseAccountId);
                logger.LogWarning("Stripe answered {Status} to {Action}: {Kind} (type={Type}, code={Code}, param={Param})",
                    statusCode, attemptedAction, refused.Kind, refused.Detail.Type, refused.Detail.Code, refused.Detail.Param);
                return refused;
            }

            return parse(body) is { } value
                ? StripeCommerceOutcome<T>.Success(value, statusCode, responseAccountId)
                : StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.UnreadableResponse, httpStatusCode: statusCode, responseAccountId: responseAccountId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Stripe timed out on {Action}; outcome unknown", attemptedAction);
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.Timeout);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Stripe connection failed on {Action}; outcome unknown", attemptedAction);
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.ConnectionFailure);
        }
    }

    private static bool IsAccountEndpoint(string path)
        => string.Equals(path, "/v1/account", StringComparison.Ordinal)
           || string.Equals(path, "/v1/accounts", StringComparison.Ordinal)
           || path.StartsWith("/v1/accounts/", StringComparison.Ordinal);

    private static string? ReadAccountIdFromBody(string body)
    {
        using var document = TryParseObject(body);
        return document is null ? null : ReadString(document.RootElement, "id");
    }

    private static JsonDocument? TryParseObject(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                return null;
            }

            return document;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<CommerceBalanceEntry> ReadBalanceEntries(JsonElement array)
    {
        var entries = new List<CommerceBalanceEntry>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var currency = ReadString(item, "currency") ?? string.Empty;
            var amount = ReadInt64(item, "amount") ?? 0L;
            entries.Add(new CommerceBalanceEntry(currency, amount));
        }

        return entries;
    }

    private static IReadOnlyDictionary<string, string> ReadStringMap(JsonElement root, string propertyName)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(propertyName, out var obj) || obj.ValueKind != JsonValueKind.Object)
            return map;

        foreach (var property in obj.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } value)
                map[property.Name] = value;
        }

        return map;
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadStringOrObjectId(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object => ReadString(value, "id"),
            _ => null,
        };
    }

    private static bool ReadBool(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool? ReadNullableBool(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static long? ReadInt64(JsonElement root, string name)
        => root.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt64(out var parsed)
            ? parsed
            : null;
}
