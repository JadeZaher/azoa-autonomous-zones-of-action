// SPDX-License-Identifier: UNLICENSED
// Registration for the credential seam; the join slice calls AddCommerceCredentials from Program.cs.

using AZOA.WebAPI.Providers.Stripe.Commerce;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

public static class CommerceCredentialsServiceCollectionExtensions
{
    /// <summary>Binds <c>Commerce:Stripe</c> and registers the resolver and its parts. A malformed slot disables commerce; it never stops the host.</summary>
    public static IServiceCollection AddCommerceCredentials(this IServiceCollection services, IConfiguration configuration, bool runHealthWorker = true)
    {
        services.AddOptions<CommerceStripeNodeOptions>().Bind(configuration.GetSection(CommerceStripeNodeOptions.SectionName));
        services.TryAddSingleton(new CommerceStripeTestOverrides());
        services.TryAddSingleton<CommerceStripeConfiguration>();
        services.AddHostedService<CommerceStripeConfigurationAtStartup>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient();

        services.TryAddSingleton<IStripeCommerceGateway, StripeCommerceGateway>();
        services.TryAddSingleton<ICommerceStripeClient, CommerceStripeClient>();
        services.TryAddSingleton<CommerceAccountCheckCache>();
        services.TryAddSingleton<CommerceNodeKeyBreaker>();
        services.TryAddSingleton<ICommerceStripeAccountProbe, CommerceStripeAccountProbe>();
        services.TryAddSingleton<ICommerceBrokerAccountSource, NodeConfigBrokerAccountSource>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICommerceKeySource, BrokerNodeConfigKeySource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICommerceKeySource, OwnKeysUnavailableKeySource>());
        services.TryAddScoped<ICommerceBindingReader, SurrealCommerceBindingReader>();
        services.TryAddScoped<CommerceCredentialResolver>();
        services.TryAddScoped<ICommerceCredentialResolver>(provider => provider.GetRequiredService<CommerceCredentialResolver>());
        services.TryAddSingleton<CommerceNodeKeyHealthProbe>();
        if (runHealthWorker) services.AddHostedService<CommerceNodeKeyHealthWorker>();
        return services;
    }

    /// <summary>Replaces the key source for <paramref name="source"/>'s mode (Phase 3b's own-keys store; tests). Two sources for one mode fail at composition.</summary>
    public static IServiceCollection UseCommerceKeySource(this IServiceCollection services, ICommerceKeySource source)
    {
        var mode = source.Mode;
        foreach (var existing in services.Where(descriptor => descriptor.ServiceType == typeof(ICommerceKeySource)
                     && ModeOf(descriptor) == mode).ToList())
            services.Remove(existing);
        services.AddSingleton(source);
        return services;
    }

    private static string? ModeOf(ServiceDescriptor descriptor) => descriptor.ImplementationInstance is ICommerceKeySource instance
        ? instance.Mode
        : descriptor.ImplementationType == typeof(BrokerNodeConfigKeySource) ? CommerceModes.Broker
        : descriptor.ImplementationType == typeof(OwnKeysUnavailableKeySource) ? CommerceModes.OwnKeys
        : null;
}

/// <summary>Evaluates the commerce slots once at startup so a malformed slot is logged at boot (one critical line, no value).</summary>
internal sealed class CommerceStripeConfigurationAtStartup(CommerceStripeConfiguration configuration) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = configuration.Current;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
