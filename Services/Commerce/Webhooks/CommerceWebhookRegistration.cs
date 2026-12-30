// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Commerce.Webhooks;

/// <summary>DI registration for the commerce webhook inbox and processor.</summary>
public static class CommerceWebhookRegistration
{
    public static IServiceCollection AddCommerceWebhooks(this IServiceCollection services)
    {
        services.AddScoped<ICommerceWebhookStore, SurrealCommerceWebhookStore>();
        services.AddScoped<CommerceWebhookService>();
        return services;
    }
}
