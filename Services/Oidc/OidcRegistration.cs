using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>DI registration for the OIDC provider; see Services/Oidc/AGENTS.md.</summary>
public static class OidcRegistration
{
    /// <summary>Registers options, stores, services and the key-rotation worker. Touches no KYC or fiat registration.</summary>
    public static IServiceCollection AddOidcProvider(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OidcOptions>().Bind(configuration.GetSection(OidcOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<IOidcStore, SurrealOidcStore>();
        services.AddSingleton<ITenantRoleDirectory, OidcTenantRoleDirectory>();
        services.AddScoped<IOidcSigningKeyService, OidcSigningKeyService>();
        services.AddScoped<IPairwiseSubjectService, PairwiseSubjectService>();
        services.AddScoped<OidcTokenValidator>();
        services.AddScoped<IOidcTokenService, OidcTokenService>();
        services.AddScoped<IOidcUserInfoService, OidcUserInfoService>();
        services.AddScoped<IOidcAuthorizeService, OidcAuthorizeService>();
        services.AddScoped<IOidcEndSessionService, OidcEndSessionService>();
        services.AddSingleton<OidcSignupThrottle>();
        services.AddScoped<IOidcSignupService, OidcSignupService>();
        services.AddScoped<IOidcMembershipService, OidcMembershipService>();
        services.AddScoped<IOidcClientRegistry, OidcClientRegistry>();
        services.AddScoped<IOidcEmailProofService, OidcEmailProofService>();
        services.AddScoped<ITenantRoleAttestationStore, SurrealTenantRoleAttestationStore>();
        services.AddScoped<ITenantRoleAttestationService, TenantRoleAttestationService>();
        services.AddHostedService<OidcKeyRotationWorker>();
        return services;
    }
}

/// <summary>
/// Decorates the node CORS provider: <see cref="ClientsPolicy"/> admits only origins of active clients' redirect URIs,
/// <see cref="PublicPolicy"/> is the open credential-free GET policy for discovery and JWKS.
/// </summary>
public sealed class OidcCorsPolicyProvider(ICorsPolicyProvider inner, IServiceScopeFactory scopes, IMemoryCache cache) : ICorsPolicyProvider
{
    /// <summary>Cache key of the active-client origin set; <see cref="SurrealOidcStore"/> evicts it on every client write.</summary>
    public const string OriginsCacheKey = "oidc:client-origins";

    private static readonly TimeSpan OriginsTtl = TimeSpan.FromSeconds(60);

    public const string ClientsPolicy = "OidcClients";
    public const string PublicPolicy = "OidcPublic";

    /// <inheritdoc/>
    public async Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        if (policyName == PublicPolicy)
            return new CorsPolicyBuilder().AllowAnyOrigin().AllowAnyHeader().WithMethods(HttpMethods.Get).Build();
        if (policyName != ClientsPolicy) return await inner.GetPolicyAsync(context, policyName);

        var builder = new CorsPolicyBuilder().WithMethods(HttpMethods.Get, HttpMethods.Post).WithHeaders("Authorization", "Content-Type");
        var origin = context.Request.Headers.Origin.FirstOrDefault();
        if (!string.IsNullOrEmpty(origin))
        {
            var origins = await cache.GetOrCreateAsync(OriginsCacheKey, async entry =>
            {
                entry.SetSize(1).SetAbsoluteExpiration(OriginsTtl);
                await using var scope = scopes.CreateAsyncScope();
                var clients = await scope.ServiceProvider.GetRequiredService<IOidcStore>().ListActiveClientsAsync(context.RequestAborted);
                return clients.SelectMany(c => c.RedirectUris).Select(OriginOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
            });
            if (origins!.Contains(origin)) builder.WithOrigins(origin);
        }
        return builder.Build();
    }

    private static string? OriginOf(string uri)
        => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed.GetLeftPart(UriPartial.Authority) : null;
}
