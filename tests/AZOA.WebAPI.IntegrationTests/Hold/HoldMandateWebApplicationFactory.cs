using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Blockchain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace AZOA.WebAPI.IntegrationTests.Hold;

/// <summary>Real host whose Algorand/Devnet provider is a local chain edge; see Hold/AGENTS.md.</summary>
public sealed class HoldMandateWebApplicationFactory : AZOATestWebApplicationFactory
{
    public FakeHoldChain Chain { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // the financial limiter stays in the pipeline; a flow just needs more permits than its own setup spends
        builder.UseSetting("RateLimiting:Financial:PermitLimit", "500");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["RateLimiting:Financial:PermitLimit"] = "500" }));
        builder.ConfigureTestServices(services =>
        {
            // tests drive the mandate sweep explicitly, so a background tick cannot race their expiry assertions
            foreach (var worker in services.Where(descriptor => descriptor.ImplementationType == typeof(AZOA.WebAPI.Services.Hold.HoldReleaseMandateWorker)).ToList())
                services.Remove(worker);
            services.RemoveAll<IValueAccessService>();
            services.AddSingleton<IValueAccessService, ReadyValueAccessService>();
            var provider = new Mock<IBlockchainProvider>(MockBehavior.Strict);
            provider.SetupGet(value => value.ChainType).Returns("Algorand");
            provider.SetupGet(value => value.ActiveNetwork).Returns(ChainNetwork.Devnet);
            provider.Setup(value => value.TryGetModule<IValueCustodyModule>(out It.Ref<IValueCustodyModule?>.IsAny))
                .Returns((out IValueCustodyModule? module) => { module = Chain; return true; });
            provider.Setup(value => value.TryGetModule<IValueTransferTransactionModule>(out It.Ref<IValueTransferTransactionModule?>.IsAny))
                .Returns((out IValueTransferTransactionModule? module) => { module = Chain; return true; });
            var original = services.Single(descriptor => descriptor.ServiceType == typeof(IBlockchainProviderFactory));
            var createOriginal = original.ImplementationFactory
                ?? throw new InvalidOperationException("The hold fixture requires the application's provider factory registration.");
            services.Remove(original);
            services.AddSingleton<IBlockchainProviderFactory>(providerServices =>
                new HoldFixtureProviderFactory((IBlockchainProviderFactory)createOriginal(providerServices), provider.Object));
        });
    }

    private sealed class HoldFixtureProviderFactory(IBlockchainProviderFactory original, IBlockchainProvider fixture) : IBlockchainProviderFactory
    {
        public ChainNetwork DefaultNetwork => original.DefaultNetwork;
        public string DefaultRailId => original.DefaultRailId;
        public IReadOnlyCollection<string> RegisteredRailIds => original.RegisteredRailIds;
        public IBlockchainProvider GetProvider(string chainType, ChainNetwork network)
            => chainType == "Algorand" && network == ChainNetwork.Devnet ? fixture : original.GetProvider(chainType, network);
        public IBlockchainProvider GetDefaultProvider() => GetProvider(original.DefaultRailId, DefaultNetwork);
        public IEnumerable<IBlockchainProvider> GetAllEnabledProviders() => original.GetAllEnabledProviders();
        public bool TryGetModule<T>(IBlockchainProvider provider, out T? module) where T : class, IBlockchainProviderModule
            => provider.TryGetModule(out module);
        public IValueRailProvider GetRailProvider(string railId, RailEnvironment environment) => original.GetRailProvider(railId, environment);
        public bool TryGetRailProvider(string railId, RailEnvironment environment,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IValueRailProvider? provider)
            => original.TryGetRailProvider(railId, environment, out provider);
    }

    private sealed class ReadyValueAccessService : IValueAccessService
    {
        public Task<ValueAccessDecision> GetDecisionAsync(Guid participantId, Guid? tenantId = null, CancellationToken ct = default)
            => Task.FromResult(new ValueAccessDecision(ValueAccessState.Ready));

        public Task<AZOAResult<bool>> RequireValueAccessAsync(Guid participantId, Guid? tenantId = null, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<bool>.Success(true));
    }
}

/// <summary>Chain process edge: quotes a fixed 1000 fee, signs nothing real and confirms every submitted transfer.</summary>
public sealed class FakeHoldChain : IValueCustodyModule, IValueTransferTransactionModule
{
    public string CapabilityName => "hold-fixture";
    public string ChainType => "Algorand";
    public bool QuoteFails { get; set; }

    public Task<AZOAResult<ValueCustodyQuote>> QuoteValueCustodyAsync(ValueCustodyQuoteRequest request, CancellationToken ct)
    {
        if (QuoteFails) return Task.FromResult(AZOAResult<ValueCustodyQuote>.Failure("The network quote is unavailable."));
        var now = DateTimeOffset.UtcNow;
        var quote = new ValueCustodyQuote(1, string.Empty, request, "genesis", "mechanics", "ALGO", 6, "1000", true, "0", "0",
            now, now.AddMinutes(10), new(request.Sender, request.Sender, "1000", "0", "0"));
        return Task.FromResult(AZOAResult<ValueCustodyQuote>.Success(quote with { QuoteId = AZOA.WebAPI.Helpers.ValueCustodyIdentity.QuoteId(quote) }));
    }

    public Task<AZOAResult<PreparedValueTransfer>> PrepareValueTransferAsync(ValueTransferIntent intent, CancellationToken ct)
        => Task.FromResult(AZOAResult<PreparedValueTransfer>.Success(new("hold-fixture-tx", "c2lnbmVk", "genesis", intent)));

    public Task<AZOAResult<ChainConfirmation>> ObserveValueTransferAsync(PreparedValueTransfer prepared, CancellationToken ct)
        => Task.FromResult(AZOAResult<ChainConfirmation>.Success(ChainConfirmation.Confirmed));

    public Task SubmitValueTransferAsync(PreparedValueTransfer prepared, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    public Task<AZOAResult<PreparedValueAcceptance>> PrepareValueAcceptanceAsync(ValueAcceptanceIntent intent, CancellationToken ct)
        => throw new NotSupportedException("The fixture recipient is always ready.");

    public Task SubmitValueAcceptanceAsync(PreparedValueAcceptance prepared, CancellationToken ct)
        => throw new NotSupportedException("The fixture recipient is always ready.");

    public Task<AZOAResult<ChainConfirmation>> ObserveValueAcceptanceAsync(PreparedValueAcceptance prepared, CancellationToken ct)
        => throw new NotSupportedException("The fixture recipient is always ready.");
}
