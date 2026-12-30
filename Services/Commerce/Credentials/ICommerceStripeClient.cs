// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Result of one guarded commerce Stripe call: either a gateway outcome or a wrapper-level refusal.</summary>
public sealed record CommerceCallResult<T>(
    StripeCommerceOutcome<T>? Outcome,
    CommerceCredentialRefusal? Refusal) where T : class
{
    public bool Succeeded => Refusal is null && Outcome is { Succeeded: true };

    public static CommerceCallResult<T> FromOutcome(StripeCommerceOutcome<T> outcome) => new(outcome, null);

    public static CommerceCallResult<T> Refused(CommerceCredentialRefusal refusal, StripeCommerceOutcome<T>? outcome = null)
        => new(outcome, refusal);
}

/// <summary>
/// Guarded commerce Stripe client. Every call accepts a resolved <see cref="CommerceStripeContext"/> rather than raw credentials;
/// <see cref="CommerceStripeClient"/> is the sole caller of <see cref="CommerceStripeContext.GatewayCredentials"/>.
/// </summary>
public interface ICommerceStripeClient
{
    Task<CommerceCallResult<StripeConnectedAccount>> CreateConnectedAccountAsync(
        CommerceStripeContext context, CommerceAccountRequest request, CancellationToken ct = default);

    Task<CommerceCallResult<StripeConnectedAccount>> GetConnectedAccountAsync(
        CommerceStripeContext context, string accountId, CancellationToken ct = default);

    Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(
        CommerceStripeContext context, string accountId, CancellationToken ct = default);

    Task<CommerceCallResult<StripeAccountLink>> CreateAccountLinkAsync(
        CommerceStripeContext context, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default);

    Task<CommerceCallResult<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(
        CommerceStripeContext context, CommerceCheckoutSessionRequest request, CancellationToken ct = default);

    Task<CommerceCallResult<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(
        CommerceStripeContext context, string sessionId, CancellationToken ct = default);

    Task<CommerceCallResult<CommercePaymentIntentResult>> GetPaymentIntentAsync(
        CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default);

    Task<CommerceCallResult<StripeTransfer>> CreateTransferAsync(
        CommerceStripeContext context, CommerceTransferRequest request, CancellationToken ct = default);

    Task<CommerceCallResult<StripeTransfer>> GetTransferAsync(
        CommerceStripeContext context, string transferId, CancellationToken ct = default);

    Task<CommerceCallResult<StripeTransferList>> ListTransfersByGroupAsync(
        CommerceStripeContext context, string transferGroup, CancellationToken ct = default);

    Task<CommerceCallResult<StripeTransferReversal>> ReverseTransferAsync(
        CommerceStripeContext context, CommerceReversalRequest request, CancellationToken ct = default);

    Task<CommerceCallResult<CommerceRefundResult>> CreateRefundAsync(
        CommerceStripeContext context, CommerceRefundRequest request, CancellationToken ct = default);

    Task<CommerceCallResult<CommerceRefundList>> ListRefundsByPaymentIntentAsync(
        CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default);

    Task<CommerceCallResult<CommerceStripeBalance>> GetBalanceAsync(
        CommerceStripeContext context, CancellationToken ct = default);

    Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(
        CommerceStripeContext context, CancellationToken ct = default);
}
