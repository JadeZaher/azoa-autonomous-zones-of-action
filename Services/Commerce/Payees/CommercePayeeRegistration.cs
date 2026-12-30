// SPDX-License-Identifier: UNLICENSED

using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AZOA.WebAPI.Services.Commerce.Payees;

/// <summary>DI registration for commerce payees, readiness evaluation, and webhook updates.</summary>
public static class CommercePayeeRegistration
{
    public static IServiceCollection AddCommercePayees(this IServiceCollection services)
    {
        services.AddDataProtection();
        services.TryAddSingleton<CommercePayeeClaimToken>();
        services.AddScoped<ICommercePayeeStore, SurrealCommercePayeeStore>();
        services.AddScoped<CommercePayeeReadiness>();
        services.AddScoped<ICommercePayeeEligibilityReader>(sp => sp.GetRequiredService<CommercePayeeReadiness>());
        services.AddScoped<CommercePayeeService>();
        services.AddScoped<ICommerceWebhookEventSink, CommercePayeeWebhookSink>();
        return services;
    }
}
