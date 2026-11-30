// SPDX-License-Identifier: UNLICENSED
// Registration for the credential seam; the join slice calls AddCommerceCredentials from Program.cs.

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

public static class CommerceCredentialsServiceCollectionExtensions
{
    /// <summary>Binds <c>Commerce:Stripe</c>, validates it at boot (fail closed) and registers the resolver and its parts.</summary>
    public static IServiceCollection AddCommerceCredentials(this IServiceCollection services, IConfiguration configuration, bool runHealthWorker = true)
    {
        services.AddOptions<CommerceStripeNodeOptions>()
            .Bind(configuration.GetSection(CommerceStripeNodeOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<CommerceStripeNodeOptions>, CommerceStripeNodeOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient();

        services.TryAddSingleton<CommerceAccountCheckCache>();
        services.TryAddSingleton<CommerceNodeKeyBreaker>();
        services.TryAddSingleton<ICommerceStripeAccountProbe, CommerceStripeAccountProbe>();
        services.TryAddSingleton<ICommerceBrokerAccountSource, NodeConfigBrokerAccountSource>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICommerceKeySource, BrokerNodeConfigKeySource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICommerceKeySource, OwnKeysUnavailableKeySource>());
        services.TryAddScoped<ICommerceBindingReader, SurrealCommerceBindingReader>();
        services.TryAddScoped<ICommerceCredentialResolver, CommerceCredentialResolver>();
        services.TryAddSingleton<CommerceNodeKeyHealthProbe>();
        if (runHealthWorker) services.AddHostedService<CommerceNodeKeyHealthWorker>();
        return services;
    }
}
