// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Providers.Stripe.Ownership;

/// <summary>Neutral question the unit rail asks about a Stripe object; see <c>Providers/Stripe/Ownership/AGENTS.md</c>.</summary>
public interface IStripeObjectOwnership
{
    /// <summary>
    /// True when commerce holds a row that created any of <paramref name="stripeObjectIds"/> (charge, PaymentIntent, refund, ...)
    /// in <paramref name="environment"/> (<c>test</c>/<c>live</c>). A read error is an error result, never <c>false</c>.
    /// </summary>
    Task<AZOAResult<bool>> IsGoodsOwnedAsync(
        string environment, IReadOnlyCollection<string?> stripeObjectIds, CancellationToken ct = default);
}
