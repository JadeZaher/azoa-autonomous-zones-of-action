// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Stripe.Ownership;

namespace AZOA.WebAPI.Services.Commerce.Ownership;

/// <summary>DI for the goods side of the coexistence rule; called by the composition root (join slice).</summary>
public static class CommerceOwnershipRegistration
{
    public static IServiceCollection AddCommerceObjectOwnership(this IServiceCollection services)
    {
        services.AddScoped<IStripeObjectOwnership, CommerceStripeObjectOwnership>();
        services.AddScoped<CommerceForeignObjectRecorder>();
        return services;
    }
}
