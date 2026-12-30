// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>
/// The sole consumer of <see cref="CommerceStripeContext.GatewayCredentials"/>. Enforces operation permissions,
/// tail-parent sanity, post-response observation (account pin / 401 probe / 403 classification), and 2xx livemode parity.
/// </summary>
public sealed class CommerceStripeClient(IStripeCommerceGateway gateway) : ICommerceStripeClient
{
    public Task<CommerceCallResult<StripeConnectedAccount>> CreateConnectedAccountAsync(
        CommerceStripeContext context, CommerceAccountRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateConnectedAccount,
            credentials => gateway.CreateConnectedAccountAsync(credentials, request, ct),
            livemodeMatches: null,
            isAccountResourceEndpoint: true,
            requireNonNullResponseAccountId: true);

    public Task<CommerceCallResult<StripeConnectedAccount>> GetConnectedAccountAsync(
        CommerceStripeContext context, string accountId, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.GetConnectedAccountAsync(credentials, accountId, ct),
            livemodeMatches: null,
            isAccountResourceEndpoint: true,
            expectedAccountResourceId: accountId?.Trim(),
            requireNonNullResponseAccountId: true);

    public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(
        CommerceStripeContext context, string accountId, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.GetConnectedAccountDiagnosticsAsync(credentials, accountId, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode is null || value.Livemode == expectedLive,
            isAccountResourceEndpoint: true,
            expectedAccountResourceId: accountId?.Trim(),
            requireNonNullResponseAccountId: true);

    public Task<CommerceCallResult<StripeAccountLink>> CreateAccountLinkAsync(
        CommerceStripeContext context, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateAccountLink,
            credentials => gateway.CreateAccountLinkAsync(credentials, accountId, refreshUrl, returnUrl, ct));

    public Task<CommerceCallResult<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(
        CommerceStripeContext context, CommerceCheckoutSessionRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateCheckoutSession,
            credentials => gateway.CreateCheckoutSessionAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(
        CommerceStripeContext context, string sessionId, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.GetCheckoutSessionAsync(credentials, sessionId, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommercePaymentIntentResult>> GetPaymentIntentAsync(
        CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.GetPaymentIntentAsync(credentials, paymentIntentId, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive,
            checkTailStripeId: true,
            tailTargetStripeId: paymentIntentId);

    public Task<CommerceCallResult<StripeTransfer>> CreateTransferAsync(
        CommerceStripeContext context, CommerceTransferRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateTransfer,
            credentials => gateway.CreateTransferAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<StripeTransfer>> GetTransferAsync(
        CommerceStripeContext context, string transferId, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.GetTransferAsync(credentials, transferId, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive,
            checkTailStripeId: true,
            tailTargetStripeId: transferId);

    public Task<CommerceCallResult<StripeTransferList>> ListTransfersByGroupAsync(
        CommerceStripeContext context, string transferGroup, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.ListTransfersByGroupAsync(credentials, transferGroup, ct),
            livemodeMatches: (value, expectedLive) => value.Transfers.All(t => t.Livemode == expectedLive));

    public Task<CommerceCallResult<StripeTransferReversal>> ReverseTransferAsync(
        CommerceStripeContext context, CommerceReversalRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.ReverseTransfer,
            credentials => gateway.ReverseTransferAsync(credentials, request, ct),
            checkTailStripeId: true,
            tailTargetStripeId: request?.TransferId);

    public Task<CommerceCallResult<CommerceRefundResult>> CreateRefundAsync(
        CommerceStripeContext context, CommerceRefundRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateRefund,
            credentials => gateway.CreateRefundAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode is null || value.Livemode == expectedLive,
            checkTailStripeId: true,
            tailTargetStripeId: request?.PaymentIntentId);

    public Task<CommerceCallResult<CommerceRefundList>> ListRefundsByPaymentIntentAsync(
        CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.ListRefundsByPaymentIntentAsync(credentials, paymentIntentId, ct),
            livemodeMatches: (value, expectedLive) => value.Refunds.All(r => r.Livemode is null || r.Livemode == expectedLive),
            checkTailStripeId: true,
            tailTargetStripeId: paymentIntentId);

    public Task<CommerceCallResult<CommerceStripeBalance>> GetBalanceAsync(
        CommerceStripeContext context, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveBalance,
            credentials => gateway.GetBalanceAsync(credentials, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(
        CommerceStripeContext context, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.GetPlatformAccountAsync(credentials, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode is null || value.Livemode == expectedLive,
            requireNonNullResponseAccountId: true);

    public Task<CommerceCallResult<CommerceCustomerResult>> CreateCustomerAsync(
        CommerceStripeContext context, CommerceCustomerRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateCustomer,
            credentials => gateway.CreateCustomerAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceSubscriptionCheckoutSessionResult>> CreateSubscriptionCheckoutSessionAsync(
        CommerceStripeContext context, CommerceSubscriptionCheckoutSessionRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateCheckoutSession,
            credentials => gateway.CreateSubscriptionCheckoutSessionAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceSubscriptionResult>> GetSubscriptionAsync(
        CommerceStripeContext context, string subscriptionId, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.RetrieveObject,
            credentials => gateway.GetSubscriptionAsync(credentials, subscriptionId, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceSubscriptionResult>> CancelSubscriptionAsync(
        CommerceStripeContext context, CommerceCancelSubscriptionRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.ManageSubscription,
            credentials => gateway.CancelSubscriptionAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommercePriceResult>> CreateRecurringPriceAsync(
        CommerceStripeContext context, CommerceCreateRecurringPriceRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.ManageSubscription,
            credentials => gateway.CreateRecurringPriceAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceSubscriptionResult>> UpdateSubscriptionPriceAsync(
        CommerceStripeContext context, CommerceUpdateSubscriptionPriceRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.ManageSubscription,
            credentials => gateway.UpdateSubscriptionPriceAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceBillingPortalSessionResult>> CreateBillingPortalSessionAsync(
        CommerceStripeContext context, CommerceBillingPortalSessionRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreateBillingPortalSession,
            credentials => gateway.CreateBillingPortalSessionAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CreateHoldPaymentIntentAsync(
        CommerceStripeContext context, CommerceCreateHoldPaymentIntentRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CreatePaymentIntent,
            credentials => gateway.CreateHoldPaymentIntentAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CapturePaymentIntentAsync(
        CommerceStripeContext context, CommerceCapturePaymentIntentRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CapturePayment,
            credentials => gateway.CapturePaymentIntentAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CancelPaymentIntentAsync(
        CommerceStripeContext context, CommerceCancelPaymentIntentRequest request, CancellationToken ct = default)
        => ExecuteAsync(context, CommerceStripeOperation.CancelPayment,
            credentials => gateway.CancelPaymentIntentAsync(credentials, request, ct),
            livemodeMatches: (value, expectedLive) => value.Livemode == expectedLive);

    private static async Task<CommerceCallResult<T>> ExecuteAsync<T>(
        CommerceStripeContext context,
        CommerceStripeOperation operation,
        Func<StripeCredentials, Task<StripeCommerceOutcome<T>>> call,
        Func<T, bool, bool>? livemodeMatches = null,
        bool isAccountResourceEndpoint = false,
        string? expectedAccountResourceId = null,
        bool requireNonNullResponseAccountId = false,
        bool checkTailStripeId = false,
        string? tailTargetStripeId = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Permits(operation))
            return CommerceCallResult<T>.Refused(new CommerceCredentialRefusal(
                CommerceCredentialRefusalCode.KeyLacksPermission,
                $"Commerce credential context ({context.Purpose}) does not permit {operation}."));

        if (context.Purpose == CommerceCredentialPurpose.Tail)
        {
            if (context.Parent is null)
                return CommerceCallResult<T>.Refused(new CommerceCredentialRefusal(
                    CommerceCredentialRefusalCode.TailParentMissing,
                    "A tail commerce context requires a parent row."));

            if (string.IsNullOrWhiteSpace(context.Parent.RecordId))
                return CommerceCallResult<T>.Refused(new CommerceCredentialRefusal(
                    CommerceCredentialRefusalCode.TailParentMismatch,
                    "A tail commerce context requires a non-empty parent record id."));

            if (checkTailStripeId
                && (string.IsNullOrWhiteSpace(context.Parent.ExpectedStripeId)
                    || !string.Equals(tailTargetStripeId?.Trim(), context.Parent.ExpectedStripeId.Trim(), StringComparison.Ordinal)))
                return CommerceCallResult<T>.Refused(new CommerceCredentialRefusal(
                    CommerceCredentialRefusalCode.TailParentMismatch,
                    "The Stripe object id does not match the tail context's parent row."));
        }

        var outcome = await call(context.GatewayCredentials());

        if (outcome.HttpStatusCode is { } statusCode)
        {
            var errorCode = outcome.Detail.Code == "none" ? null : outcome.Detail.Code;
            // On connected-account resource endpoints (/v1/accounts, /v1/accounts/{id}), the JSON id is the
            // target payee's account, not the binding's pinned platform account.
            var observedAccountId = isAccountResourceEndpoint && statusCode is >= 200 and < 300
                ? null
                : outcome.ResponseAccountId;

            var refusal = await context.ObserveResponseAsync(statusCode, errorCode, observedAccountId);
            if (refusal is not null)
                return CommerceCallResult<T>.Refused(refusal, outcome);

            if (requireNonNullResponseAccountId
                && statusCode is >= 200 and < 300
                && string.IsNullOrWhiteSpace(outcome.ResponseAccountId))
            {
                return CommerceCallResult<T>.Refused(new CommerceCredentialRefusal(
                    CommerceCredentialRefusalCode.AccountMismatch,
                    "The Stripe account response did not include an account id."), outcome);
            }

            if (isAccountResourceEndpoint
                && statusCode is >= 200 and < 300
                && !string.IsNullOrWhiteSpace(expectedAccountResourceId)
                && outcome.ResponseAccountId is not null
                && !string.Equals(outcome.ResponseAccountId, expectedAccountResourceId, StringComparison.Ordinal))
            {
                return CommerceCallResult<T>.Refused(new CommerceCredentialRefusal(
                    CommerceCredentialRefusalCode.AccountMismatch,
                    "The Stripe response belongs to a different connected account than requested."), outcome);
            }
        }

        if (outcome.Succeeded && outcome.Value is not null && livemodeMatches is not null)
        {
            var expectedLive = string.Equals(context.Environment, "live", StringComparison.Ordinal);
            if (!livemodeMatches(outcome.Value, expectedLive))
            {
                return CommerceCallResult<T>.Refused(new CommerceCredentialRefusal(
                    CommerceCredentialRefusalCode.KeyEnvironmentMismatch,
                    $"Stripe returned a response whose livemode does not match the {context.Environment} commerce context."), outcome);
            }
        }

        return CommerceCallResult<T>.FromOutcome(outcome);
    }
}
