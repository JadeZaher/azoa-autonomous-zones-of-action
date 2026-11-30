// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Stripe.Ownership;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce.Ownership;

/// <summary>Answers "is this Stripe object goods-owned" from commerce's own payment and claim rows (I16), account-scoped and index-backed.</summary>
public sealed class CommerceStripeObjectOwnership : IStripeObjectOwnership
{
    // Each is one equality lookup on a unique index (environment, stripe_account_id, stripe_payment_intent_id); projections, never SELECT *.
    public const string PaymentStatement =
        "SELECT VALUE stripe_payment_intent_id FROM commerce_payment WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_payment_intent_id = $_pi LIMIT 1";

    public const string ClaimStatement =
        "SELECT VALUE stripe_payment_intent_id FROM commerce_payment_claim WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_payment_intent_id = $_pi LIMIT 1";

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
            var accounts = string.IsNullOrWhiteSpace(stripeAccountId)
                ? (await _executor.QueryAsync<string>(SurrealQuery.Of(BrokerAccountsStatement).WithParam("_env", environment), ct)).Distinct().ToArray()
                : [stripeAccountId.Trim()];

            foreach (var account in accounts)
            {
                if (await AnyAsync(SurrealQuery.Of(PaymentStatement), environment, account, paymentIntentId.Trim(), ct)
                    || await AnyAsync(SurrealQuery.Of(ClaimStatement), environment, account, paymentIntentId.Trim(), ct))
                    return AZOAResult<bool>.Success(true);
            }

            return AZOAResult<bool>.Success(false);
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, $"Commerce ownership read failed: {ex.Message}");
        }
    }

    private async Task<bool> AnyAsync(SurrealQuery statement, string environment, string account, string paymentIntentId, CancellationToken ct)
    {
        var query = statement.WithParam("_env", environment).WithParam("_acct", account).WithParam("_pi", paymentIntentId);
        return (await _executor.QueryAsync<string>(query, ct)).Any();
    }
}
