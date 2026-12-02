using System.Net;
using AZOA.WebAPI.Providers.Blockchain.Algorand;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Providers;

public sealed class AlgorandNetworkGuardTests
{
    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond());
    }

    private static IConfiguration Config(string mode) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Blockchain:Mode"] = mode,
        ["Blockchain:Chains:0:ChainType"] = "Algorand",
        ["Blockchain:Chains:0:Devnet:NodeUrl"] = "https://node.example",
        ["Blockchain:Chains:0:Devnet:IsEnabled"] = "true",
        ["Blockchain:Chains:0:Testnet:IsEnabled"] = "false",
    }).Build();

    private static HttpResponseMessage Params(string genesisId)
        => new(HttpStatusCode.OK) { Content = new StringContent($"{{\"genesis-id\":\"{genesisId}\"}}") };

    [Fact]
    public async Task A_mainnet_node_configured_as_Devnet_aborts_boot()
    {
        var act = () => AlgorandNetworkGuard.EnsureNoMainnetBehindTestNetworksAsync(
            Config("Live"), NullLogger.Instance, new StubHandler(() => Params("mainnet-v1.0")));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*mainnet-v1.0*");
    }

    [Fact]
    public async Task A_testnet_node_boots_and_an_unreachable_node_does_not_block()
    {
        await AlgorandNetworkGuard.EnsureNoMainnetBehindTestNetworksAsync(
            Config("Live"), NullLogger.Instance, new StubHandler(() => Params("testnet-v1.0")));
        await AlgorandNetworkGuard.EnsureNoMainnetBehindTestNetworksAsync(
            Config("Live"), NullLogger.Instance, new StubHandler(() => throw new HttpRequestException("down")));
    }

    [Fact]
    public async Task Simulated_mode_never_probes()
    {
        await AlgorandNetworkGuard.EnsureNoMainnetBehindTestNetworksAsync(
            Config("Simulated"), NullLogger.Instance, new StubHandler(() => throw new InvalidOperationException("probed")));
    }
}
