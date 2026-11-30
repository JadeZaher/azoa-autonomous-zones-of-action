// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Ownership;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce.Ownership;

/// <summary>Answers "is this Stripe object goods-owned" from commerce's own payment, claim and refund rows (I16).</summary>
public sealed class CommerceStripeObjectOwnership : IStripeObjectOwnership
{
    private const string PaymentStatement =
        "SELECT * FROM commerce_payment WHERE environment = $_env "
        + "AND (stripe_payment_intent_id INSIDE $_ids OR stripe_charge_id INSIDE $_ids) LIMIT 1";

    private const string ClaimStatement =
        "SELECT * FROM commerce_payment_claim WHERE environment = $_env AND stripe_payment_intent_id INSIDE $_ids LIMIT 1";

    private const string RefundStatement =
        "SELECT * FROM commerce_refund WHERE environment = $_env AND stripe_refund_id INSIDE $_ids LIMIT 1";

    private readonly ISurrealExecutor _executor;

    public CommerceStripeObjectOwnership(ISurrealExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> IsGoodsOwnedAsync(
        string environment, IReadOnlyCollection<string?> stripeObjectIds, CancellationToken ct = default)
    {
        var ids = (stripeObjectIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim()).Distinct().ToArray();
        if (ids.Length == 0)
            return AZOAResult<bool>.Success(false);

        try
        {
            var owned = await AnyAsync<CommercePayment>(SurrealQuery.Of(PaymentStatement), environment, ids, ct)
                || await AnyAsync<CommercePaymentClaim>(SurrealQuery.Of(ClaimStatement), environment, ids, ct)
                || await AnyAsync<CommerceRefund>(SurrealQuery.Of(RefundStatement), environment, ids, ct);
            return AZOAResult<bool>.Success(owned);
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, $"Commerce ownership read failed: {ex.Message}");
        }
    }

    private async Task<bool> AnyAsync<T>(SurrealQuery statement, string environment, string[] ids, CancellationToken ct)
        where T : class, new()
    {
        var query = statement.WithParam("_env", environment).WithParam("_ids", ids);
        var rows = await _executor.QueryAsync<T>(query, ct);
        return rows?.Any() == true;
    }
}
