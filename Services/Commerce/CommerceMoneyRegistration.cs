// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Core.Webhooks;
using AZOA.WebAPI.Services.Commerce.Disputes;
using AZOA.WebAPI.Services.Commerce.Funds;
using AZOA.WebAPI.Services.Commerce.Holds;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Ledger;
using AZOA.WebAPI.Services.Commerce.Notifications;
using AZOA.WebAPI.Services.Commerce.Orders;
using AZOA.WebAPI.Services.Commerce.Payouts;
using AZOA.WebAPI.Services.Commerce.Reconciliation;
using AZOA.WebAPI.Services.Commerce.Refunds;
using AZOA.WebAPI.Services.Commerce.Registration;
using AZOA.WebAPI.Services.Commerce.Subscriptions;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AZOA.WebAPI.Services.Commerce;

/// <summary>DI registration for the commerce money engine, project tracking, partner callbacks, and webhook sink.</summary>
public static class CommerceMoneyRegistration
{
    public static IServiceCollection AddCommerceMoneyEngine(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CommerceMoneyOptions>().Bind(configuration.GetSection(CommerceMoneyOptions.SectionName));
        services.TryAddSingleton<WebhookSsrfGuard>();
        services.TryAddSingleton<WebhookHmacSigner>();
        services.AddHttpClient(CommercePartnerCallbackDispatcher.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
            })
            .ConfigurePrimaryHttpMessageHandler(WebhookHttpTransport.CreateHandler);
        services.AddScoped<ICommercePartnerCallbackDispatcher, CommercePartnerCallbackDispatcher>();
        services.AddScoped<ICommerceMoneyStore, SurrealCommerceMoneyStore>();
        services.AddScoped<ICommerceHolonRelationWriter, SurrealCommerceHolonRelationWriter>();
        services.AddScoped<ICommerceHolonProjector, CommerceHolonProjector>();
        services.AddScoped<CommerceBalanceReader>();
        services.AddScoped<TenantFundsService>();
        services.AddScoped<CommerceSubProductService>();
        services.AddScoped<CommerceProjectTrackingService>();
        services.AddScoped<CommerceOrderService>();
        services.AddScoped<CommerceOrderWebhookSink>();
        services.AddScoped<ICommerceWebhookEventSink>(sp => sp.GetRequiredService<CommerceOrderWebhookSink>());
        services.AddScoped<CommerceDisputeWebhookSink>();
        services.AddScoped<ICommerceWebhookEventSink>(sp => sp.GetRequiredService<CommerceDisputeWebhookSink>());
        services.AddScoped<CommerceSubscriptionWebhookSink>();
        services.AddScoped<ICommerceWebhookEventSink>(sp => sp.GetRequiredService<CommerceSubscriptionWebhookSink>());
        services.AddScoped<CommerceExternalRefundWebhookSink>();
        services.AddScoped<ICommerceWebhookEventSink>(sp => sp.GetRequiredService<CommerceExternalRefundWebhookSink>());
        services.AddScoped<CommerceHolonBackfillService>();
        services.AddSingleton<ICommercePayoutApprovalGate, HmacPayoutApprovalGate>();
        services.AddHostedService<CommerceReconciliationWorker>();
        services.AddScoped<CommerceReleaseService>();
        services.AddScoped<CommercePayoutService>();
        services.AddScoped<CommerceRefundService>();
        services.AddScoped<CommerceSubscriptionService>();
        services.AddScoped<CommerceHoldService>();
        return services;
    }
}
