// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Fiat;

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
}
