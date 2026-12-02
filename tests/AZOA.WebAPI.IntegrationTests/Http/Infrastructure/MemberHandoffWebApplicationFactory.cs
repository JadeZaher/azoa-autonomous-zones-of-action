using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Providers.Blockchain;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace AZOA.WebAPI.IntegrationTests.Http.Infrastructure;

public sealed class MemberHandoffWebApplicationFactory : HttpFlowWebApplicationFactory
{
    /// <summary>What the Algorand chain edge reports for any address; flows set it before linking.</summary>
    public ChainReading Chain { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        var settings = new Dictionary<string, string?>
        {
            ["Tenant:ClaimInvites:ReturnTokenToTenant"] = "false",
            ["Fiat:OffRamp:RequestVoidEnabled"] = "true",
            ["Tenant:ClaimInvites:Enabled"] = "true",
            ["Kyc:OperatorAttestation:Enabled"] = "true",
            ["Tenant:ClaimInvites:StubDeliveryAcknowledged"] = "true",
            ["Tenant:ClaimInvites:HostedBaseUrl"] = "https://node.example",
            ["Tenant:ClaimInvites:AllowedReturnOrigins:0"] = "https://app.example",
        };
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
        builder.ConfigureTestServices(services =>
        {
            var provider = new Mock<IBlockchainProvider>();
            provider.Setup(value => value.GetBalanceAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Chain.Unreadable ? AZOAResult<string>.Failure("The chain is unreachable.") : AZOAResult<string>.Success(Chain.Native));
            provider.Setup(value => value.GetTokensByOwnerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => AZOAResult<List<Dictionary<string, object>>>.Success(
                    Chain.AssetAmounts.Select(amount => new Dictionary<string, object> { ["assetId"] = "1", ["amount"] = amount }).ToList()));
            var original = services.Single(descriptor => descriptor.ServiceType == typeof(IBlockchainProviderFactory));
            var createOriginal = original.ImplementationFactory
                ?? throw new InvalidOperationException("The link fixture requires the application's provider factory registration.");
            services.Remove(original);
            services.AddSingleton<IBlockchainProviderFactory>(providerServices =>
                new ChainEdgeFactory((IBlockchainProviderFactory)createOriginal(providerServices), provider.Object));
            services.Configure<PolicySchemeOptions>("TestAuthForward", options => options.ForwardDefaultSelector = context =>
                context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? JwtBearerDefaults.AuthenticationScheme
                    : context.Request.Headers.ContainsKey("X-Api-Key") ? ApiKeyAuthenticationHandler.SchemeName : TestAuthHandler.SchemeName);
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.ForwardAuthenticate = null;
                options.ForwardChallenge = null;
                options.ForwardDefaultSelector = context => context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? null : TestAuthHandler.SchemeName;
            });
        });
    }

    /// <summary>Algorand reads as the real provider formats them: native as a fixed-point ALGO string, assets as base-unit integers.</summary>
    public sealed class ChainReading
    {
        public string Native { get; set; } = "0.000000";
        public bool Unreadable { get; set; }
        public List<string> AssetAmounts { get; } = [];
        public void Reset() { Native = "0.000000"; Unreadable = false; AssetAmounts.Clear(); }
    }

    private sealed class ChainEdgeFactory(IBlockchainProviderFactory original, IBlockchainProvider edge) : IBlockchainProviderFactory
    {
        public ChainNetwork DefaultNetwork => original.DefaultNetwork;
        public string DefaultRailId => original.DefaultRailId;
        public IReadOnlyCollection<string> RegisteredRailIds => original.RegisteredRailIds;
        public IBlockchainProvider GetProvider(string chainType, ChainNetwork network)
            => chainType == "Algorand" ? edge : original.GetProvider(chainType, network);
        public IBlockchainProvider GetDefaultProvider() => original.GetDefaultProvider();
        public IEnumerable<IBlockchainProvider> GetAllEnabledProviders() => original.GetAllEnabledProviders();
        public bool TryGetModule<T>(IBlockchainProvider provider, out T? module) where T : class, IBlockchainProviderModule
            => provider.TryGetModule(out module);
        public IValueRailProvider GetRailProvider(string railId, RailEnvironment environment) => original.GetRailProvider(railId, environment);
        public bool TryGetRailProvider(string railId, RailEnvironment environment,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IValueRailProvider? provider)
            => original.TryGetRailProvider(railId, environment, out provider);
    }
}
