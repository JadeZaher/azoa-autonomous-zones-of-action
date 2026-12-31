// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Stripe.Ownership;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce.Ownership;

/// <summary>Optional goods-rail subscription ownership check implemented by <see cref="CommerceStripeObjectOwnership"/>.</summary>
public interface ICommerceSubscriptionOwnership
{
    Task<AZOAResult<bool>> IsSubscriptionOwnedAsync(
        string environment, string? stripeAccountId, string? stripeSubscriptionId, CancellationToken ct = default);

    Task<AZOAResult<bool>> IsSubscriptionSessionOwnedAsync(
        string environment, string? stripeAccountId, string? checkoutSessionId, CancellationToken ct = default);
}

/// <summary>Answers "is this Stripe object goods-owned" from commerce's own payment, claim, hold, and subscription rows (I16), account-scoped and index-backed.</summary>
public sealed class CommerceStripeObjectOwnership : IStripeObjectOwnership, ICommerceSubscriptionOwnership
{
    // Each is one equality lookup on a unique index (environment, stripe_account_id, <object_id>); projections, never SELECT *.
    public const string PaymentStatement =
        "SELECT VALUE stripe_payment_intent_id FROM commerce_payment WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_payment_intent_id = $_pi LIMIT 1";

    public const string ClaimStatement =
        "SELECT VALUE stripe_payment_intent_id FROM commerce_payment_claim WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_payment_intent_id = $_pi LIMIT 1";

    public const string HoldStatement =
        "SELECT VALUE payment_intent_id FROM commerce_hold WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND payment_intent_id = $_pi LIMIT 1";

    public const string SubscriptionStatement =
        "SELECT VALUE stripe_subscription_id FROM commerce_subscription WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_subscription_id = $_sub LIMIT 1";

    public const string SubscriptionSessionStatement =
        "SELECT VALUE stripe_checkout_session_id FROM commerce_subscription WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_checkout_session_id = $_cs LIMIT 1";

    // The unit rail does not know the platform account; the broker bindings pin it. The table is one row per sub-product.
    public const string BrokerAccountsStatement =
        "SELECT VALUE stripe_account_id FROM commerce_credential_binding WHERE environment = $_env "
        + "AND mode = 'broker' AND state != 'revoked'";

    private readonly ISurrealExecutor _executor;

    public CommerceStripeObjectOwnership(ISurrealExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> IsGoodsOwnedAsync(
        string environment, string? stripeAccountId, string? paymentIntentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            return AZOAResult<bool>.Success(false);

        try
        {
            var accounts = await ResolveAccountsAsync(environment, stripeAccountId, ct);
            var trimmed = paymentIntentId.Trim();

            foreach (var account in accounts)
            {
                if (await AnyAsync(SurrealQuery.Of(PaymentStatement), environment, account, "_pi", trimmed, ct)
                    || await AnyAsync(SurrealQuery.Of(ClaimStatement), environment, account, "_pi", trimmed, ct)
                    || await AnyAsync(SurrealQuery.Of(HoldStatement), environment, account, "_pi", trimmed, ct))
                    return AZOAResult<bool>.Success(true);
            }

            return AZOAResult<bool>.Success(false);
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Commerce ownership read failed.");
        }
    }

    /// <summary>True when commerce owns a <c>commerce_subscription</c> row matching <paramref name="stripeSubscriptionId"/>.</summary>
    public async Task<AZOAResult<bool>> IsSubscriptionOwnedAsync(
        string environment, string? stripeAccountId, string? stripeSubscriptionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeSubscriptionId))
            return AZOAResult<bool>.Success(false);

        try
        {
            var accounts = await ResolveAccountsAsync(environment, stripeAccountId, ct);
            var trimmed = stripeSubscriptionId.Trim();

            foreach (var account in accounts)
            {
                if (await AnyAsync(SurrealQuery.Of(SubscriptionStatement), environment, account, "_sub", trimmed, ct))
                    return AZOAResult<bool>.Success(true);
            }

            return AZOAResult<bool>.Success(false);
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Commerce subscription ownership read failed.");
        }
    }

    /// <summary>True when commerce owns a <c>commerce_subscription</c> row matching <paramref name="checkoutSessionId"/>.</summary>
    public async Task<AZOAResult<bool>> IsSubscriptionSessionOwnedAsync(
        string environment, string? stripeAccountId, string? checkoutSessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(checkoutSessionId))
            return AZOAResult<bool>.Success(false);

        try
        {
            var accounts = await ResolveAccountsAsync(environment, stripeAccountId, ct);
            var trimmed = checkoutSessionId.Trim();

            foreach (var account in accounts)
            {
                if (await AnyAsync(SurrealQuery.Of(SubscriptionSessionStatement), environment, account, "_cs", trimmed, ct))
                    return AZOAResult<bool>.Success(true);
            }

            return AZOAResult<bool>.Success(false);
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Commerce subscription checkout session ownership read failed.");
        }
    }

    private async Task<string[]> ResolveAccountsAsync(string environment, string? stripeAccountId, CancellationToken ct)
        => string.IsNullOrWhiteSpace(stripeAccountId)
            ? (await _executor.QueryAsync<string>(SurrealQuery.Of(BrokerAccountsStatement).WithParam("_env", environment), ct)).Distinct().ToArray()
            : [stripeAccountId.Trim()];

    private async Task<bool> AnyAsync(SurrealQuery statement, string environment, string account, string idParam, string idValue, CancellationToken ct)
    {
        var query = statement.WithParam("_env", environment).WithParam("_acct", account).WithParam(idParam, idValue);
        return (await _executor.QueryAsync<string>(query, ct)).Any();
    }
}
