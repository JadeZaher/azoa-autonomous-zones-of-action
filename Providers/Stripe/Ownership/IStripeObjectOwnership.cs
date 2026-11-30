// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Providers.Stripe.Ownership;

/// <summary>Neutral question the unit rail asks about a Stripe object; see <c>Providers/Stripe/Ownership/AGENTS.md</c>.</summary>
public interface IStripeObjectOwnership
{
    /// <summary>
    /// True when commerce holds a payment (or its pre-creation claim) for <paramref name="paymentIntentId"/> in
    /// <paramref name="environment"/> (<c>test</c>/<c>live</c>) on <paramref name="stripeAccountId"/>. A null account means the
    /// platform account the event arrived on. A read error is an error result, never <c>false</c>.
    /// </summary>
    Task<AZOAResult<bool>> IsGoodsOwnedAsync(
        string environment, string? stripeAccountId, string? paymentIntentId, CancellationToken ct = default);
}
