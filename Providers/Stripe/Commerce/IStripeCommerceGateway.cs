// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Providers.Stripe.Commerce;

/// <summary>Opens a Stripe-managed-risk connected account for a payee. Idempotent on <see cref="IdempotencyKey"/>.</summary>
public sealed record CommerceAccountRequest(string ClaimId, string SubjectId, string Country, string IdempotencyKey);

/// <summary>A transfer from the platform balance to a connected account.</summary>
public sealed record CommerceTransferRequest(
    string IntentId, string ConnectedAccountId, long AmountMinorUnits, string Currency, string TransferGroup, string IdempotencyKey);

/// <summary>A reversal of part or all of a transfer, pulling money back from the connected account.</summary>
public sealed record CommerceReversalRequest(string TransferId, long AmountMinorUnits, string IntentId, string IdempotencyKey);

/// <summary>Commerce-side Stripe seam: every call returns a typed outcome that separates definite from ambiguous.</summary>
public interface IStripeCommerceGateway
{
    Task<StripeCommerceOutcome<StripeConnectedAccount>> CreateConnectedAccountAsync(
        StripeCredentials credentials, CommerceAccountRequest request, CancellationToken ct = default);

    Task<StripeCommerceOutcome<StripeConnectedAccount>> GetConnectedAccountAsync(
        StripeCredentials credentials, string accountId, CancellationToken ct = default);

    Task<StripeCommerceOutcome<StripeAccountLink>> CreateAccountLinkAsync(
        StripeCredentials credentials, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default);

    Task<StripeCommerceOutcome<StripeTransfer>> CreateTransferAsync(
        StripeCredentials credentials, CommerceTransferRequest request, CancellationToken ct = default);

    Task<StripeCommerceOutcome<StripeTransfer>> GetTransferAsync(
        StripeCredentials credentials, string transferId, CancellationToken ct = default);

    /// <summary>Find-first: one page (100) of the platform's transfers in a group, used to resolve an ambiguous create.</summary>
    Task<StripeCommerceOutcome<StripeTransferList>> ListTransfersByGroupAsync(
        StripeCredentials credentials, string transferGroup, CancellationToken ct = default);

    /// <summary>Reverses a transfer. A connected account with an empty balance yields <see cref="StripeRefusalReason.ConnectedBalanceInsufficient"/>.</summary>
    Task<StripeCommerceOutcome<StripeTransferReversal>> ReverseTransferAsync(
        StripeCredentials credentials, CommerceReversalRequest request, CancellationToken ct = default);

    /// <summary>Creates a commerce hosted Checkout Session (<c>mode=payment</c>, <c>azoa_rail=goods</c>).</summary>
    Task<StripeCommerceOutcome<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(
        StripeCredentials credentials, CommerceCheckoutSessionRequest request, CancellationToken ct = default);

    /// <summary>Re-reads one Checkout Session server-side.</summary>
    Task<StripeCommerceOutcome<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(
        StripeCredentials credentials, string sessionId, CancellationToken ct = default);

    /// <summary>Re-reads one PaymentIntent server-side.</summary>
    Task<StripeCommerceOutcome<CommercePaymentIntentResult>> GetPaymentIntentAsync(
        StripeCredentials credentials, string paymentIntentId, CancellationToken ct = default);

    /// <summary>Creates a refund against a commerce PaymentIntent.</summary>
    Task<StripeCommerceOutcome<CommerceRefundResult>> CreateRefundAsync(
        StripeCredentials credentials, CommerceRefundRequest request, CancellationToken ct = default);

    /// <summary>Lists one page (100) of refunds for a PaymentIntent.</summary>
    Task<StripeCommerceOutcome<CommerceRefundList>> ListRefundsByPaymentIntentAsync(
        StripeCredentials credentials, string paymentIntentId, CancellationToken ct = default);

    /// <summary>Reads the platform account's available and pending balances.</summary>
    Task<StripeCommerceOutcome<CommerceStripeBalance>> GetBalanceAsync(
        StripeCredentials credentials, CancellationToken ct = default);

    /// <summary>Reads the platform account diagnostics (<c>GET /v1/account</c>).</summary>
    Task<StripeCommerceOutcome<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(
        StripeCredentials credentials, CancellationToken ct = default);

    /// <summary>Reads full connected account diagnostics (<c>GET /v1/accounts/{accountId}</c>).</summary>
    Task<StripeCommerceOutcome<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(
        StripeCredentials credentials, string accountId, CancellationToken ct = default);
}
