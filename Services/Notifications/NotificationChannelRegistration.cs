// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Core.Webhooks;
using AZOA.WebAPI.Providers.Stores.Surreal;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AZOA.WebAPI.Services.Notifications;

public static class NotificationChannelRegistration
{
    public static IServiceCollection AddNotificationChannels(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(_ => WebPushOptions.FromConfiguration(configuration));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IOperatorAlertSink, EmailOperatorAlertSink>();
        services.AddHttpClient(WebPushOptions.HttpClientName, (sp, client) =>
            {
                client.Timeout = sp.GetRequiredService<WebPushOptions>().Timeout;
            })
            .ConfigurePrimaryHttpMessageHandler(WebhookHttpTransport.CreateHandler);

        services.AddScoped<IWebPushDeliveryService, WebPushDeliveryService>();
        services.AddScoped<INotificationChannelStore, SurrealNotificationChannelStore>();
        services.AddScoped<IMemberNotificationFanoutService, MemberNotificationFanoutService>();
        services.AddScoped<IMoneyMailChannel, OutboundMailMoneyChannel>();
        services.AddSingleton<IMoneyNotificationQueue>(_ => new MoneyNotificationQueue());
        services.AddScoped<IMoneyEventNotifier, MoneyEventNotifier>();
        services.AddScoped<MoneyNotificationDelivery>();
        services.AddHostedService<MoneyNotificationDispatcher>();
        return services;
    }
}
