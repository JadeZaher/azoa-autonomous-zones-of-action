using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.IntegrationTests.CustodyOperators;
using AZOA.WebAPI.IntegrationTests.NodeAdmin;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Blockchain.Algorand;
using AZOA.WebAPI.Providers.Blockchain.Simulated;
using AZOA.WebAPI.Services.Custody;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.SimulatedRail;

/// <summary>A Live-mode, Platform-custody host serving the simulated rail beside Algorand (the production posture plus the switch).</summary>
public sealed class SimulatedRailFactory : CustodyEnabledFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> ExtraSettings =>
        [.. base.ExtraSettings, new(AZOA.WebAPI.Providers.Blockchain.SimulatedRail.EnabledConfigurationPath, "true")];
}

/// <summary>
/// The simulated rail as an additional rail on a live node: per-chain routing, custody, isolation, posture gate at boot and at
/// use, and restart behaviour. See <c>Providers/Blockchain/AGENTS.md</c> §simulated-rail. Requires the local SurrealDB test server.
/// </summary>
public sealed class SimulatedRailFlowTests(SimulatedRailFactory factory)
    : CustodyFlowTestBase(factory), IClassFixture<SimulatedRailFactory>
{
    private static readonly RailAmount Ten = RailAmount.OfChainAsset(10);

    [Fact]
    public async Task Live_node_mints_simulated_wallets_beside_algorand_and_settles_only_the_simulated_chain_on_the_simulated_provider()
    {
        var holder = await CustodyOperatorAsync("rail-one");

        var simulated = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "simulated", label = "zz-sim treasury" }, holder);
        simulated.Status.Should().Be(HttpStatusCode.Created, simulated.Body.ToString());
        AssertNoKeyMaterial(simulated);
        simulated.Result.GetProperty("chain").GetString().Should().Be("Simulated", "responses carry the chain so no UI confuses sim value");
        var simAddress = simulated.Result.GetProperty("address").GetString()!;
        simAddress.Should().StartWith("sim:simulated:");

        var algorand = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "algorand", label = "zz-live float" }, holder);
        algorand.Status.Should().Be(HttpStatusCode.Created, algorand.Body.ToString());
        algorand.Result.GetProperty("address").GetString().Should().NotStartWith(SimulatedBlockchainProvider.SimPrefix);

        // One custody story: the simulated key sits on the same encrypted wallet row as the Algorand key.
        using (var scope = Factory.Services.CreateScope())
        {
            var row = (await scope.ServiceProvider.GetRequiredService<IWalletStore>()
                .GetByIdAsync(Guid.Parse(simulated.Result.GetProperty("id").GetString()!))).Result!;
            row.EncryptedPrivateKey.Should().NotBeNullOrWhiteSpace();
            row.ChainType.Should().Be("Simulated");
        }

        // Per-chain routing: only the Simulated chain reaches the simulated provider; Algorand keeps its live provider.
        var providers = Factory.Services.GetRequiredService<IBlockchainProviderFactory>();
        var simProvider = providers.GetProvider("Simulated", providers.DefaultNetwork);
        simProvider.Should().BeOfType<SimulatedBlockchainProvider>();
        providers.GetProvider("Algorand", providers.DefaultNetwork).Should().BeOfType<AlgorandProvider>();

        // Synthetic events on the simulated rail: mint into the system wallet, move to a second sim account.
        var other = SimulatedBlockchainProvider.SimAddress("Simulated", "zz-child");
        var mint = await simProvider.MintAsync("zz-unit", Ten, "Fungible", simAddress);
        mint.IsError.Should().BeFalse(mint.Message);
        (await simProvider.TransferAsync(mint.Result!, simAddress, other, RailAmount.OfChainAsset(4))).IsError.Should().BeFalse();
        (await simProvider.GetBalanceAsync(other, mint.Result)).Result.Should().Be("4");

        var health = await HealthEntryAsync(Client, "simulated-rail");
        health.GetProperty("status").GetString().Should().Be("Healthy");
        health.GetProperty("description").GetString().Should().Contain("enabled").And.Contain("test-network");
    }

    [Fact]
    public async Task Simulated_value_never_bridges_to_a_live_rail()
    {
        using var scope = Factory.Services.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<ICrossChainBridgeService>();
        var recipient = SimulatedBlockchainProvider.SimAddress("Simulated", "zz-bridge");

        foreach (var (source, target) in new[] { ("Simulated", "Algorand"), ("Algorand", "Simulated") })
        {
            var refused = await bridge.InitiateBridgeAsync(source, target, "zz-unit", recipient, Guid.NewGuid(), Ten);
            refused.IsError.Should().BeTrue();
            refused.Message.Should().Contain(AZOA.WebAPI.Providers.Blockchain.SimulatedRail.CrossRailCode, $"{source}->{target}");
        }
    }

    [Fact]
    public async Task Real_value_posture_refuses_boot_and_a_posture_flip_refuses_at_use()
    {
        var holder = await CustodyOperatorAsync("rail-flip");

        using var armedAtBoot = Factory.WithWebHostBuilder(host => host.UseSetting("Blockchain:Bridge:RealValueEnabled", "true"));
        var boot = () => armedAtBoot.CreateClient();
        boot.Should().Throw<Exception>().Where(exception => Describe(exception).Contains(
            AZOA.WebAPI.Providers.Blockchain.SimulatedRail.EnabledConfigurationPath));

        using var flipped = Factory.WithWebHostBuilder(_ => { });
        using var client = flipped.CreateClient();
        flipped.Services.GetRequiredService<IConfiguration>()["Blockchain:Bridge:RealValueEnabled"] = "true";

        var refused = await SendOnAsync(client, HttpMethod.Post, Wallets, new { chain = "simulated", label = "zz-after-flip" }, holder);
        refused.Status.Should().Be(HttpStatusCode.BadRequest, refused.Body.ToString());
        refused.Body.GetRawText().Should().Contain(AZOA.WebAPI.Providers.Blockchain.SimulatedRail.RealValuePostureCode);
        var providers = flipped.Services.GetRequiredService<IBlockchainProviderFactory>();
        providers.Invoking(factory => factory.GetProvider("Simulated", factory.DefaultNetwork))
            .Should().Throw<SimulatedRailUnavailableException>();
        (await HealthEntryAsync(client, "simulated-rail")).GetProperty("status").GetString().Should().Be("Degraded");
    }

    [Fact]
    public async Task After_a_restart_simulated_rows_persist_and_the_in_memory_ledger_reads_reset()
    {
        var holder = await CustodyOperatorAsync("rail-restart");
        var created = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "simulated", label = "zz-restart" }, holder);
        created.Status.Should().Be(HttpStatusCode.Created, created.Body.ToString());
        var id = created.Result.GetProperty("id").GetString()!;
        var address = created.Result.GetProperty("address").GetString()!;
        var before = Factory.Services.GetRequiredService<IBlockchainProviderFactory>().GetProvider("Simulated", ChainNetwork.Devnet);
        var token = (await before.MintAsync("zz-restart-unit", Ten, "Fungible", address)).Result!;
        (await before.GetBalanceAsync(address, token)).Result.Should().Be("10");

        using var restarted = Factory.WithWebHostBuilder(_ => { });
        using var client = restarted.CreateClient();
        var listed = await SendOnAsync(client, HttpMethod.Get, Wallets + "?status=active", null, holder);
        listed.Status.Should().Be(HttpStatusCode.OK, listed.Body.ToString());
        listed.Result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).Should().Contain(id);

        var after = restarted.Services.GetRequiredService<IBlockchainProviderFactory>().GetProvider("Simulated", ChainNetwork.Devnet);
        after.Should().NotBeSameAs(before);
        (await after.GetBalanceAsync(address, token)).Result.Should().Be("0", "the simulated ledger is in-process and resets on restart");
        (await after.MintAsync("zz-restart-unit", Ten, "Fungible", address)).IsError.Should().BeFalse("the persisted wallet keeps working");
    }

    private async Task<string> CustodyOperatorAsync(string username)
    {
        var root = await RootLoginAsync();
        return (await CreateActiveAdminAsync(root, root, username, NodeAdminPermissions.CustodyOperatorRoleId)).Token;
    }

    private static async Task<Call> SendOnAsync(HttpClient client, HttpMethod method, string path, object? body, string token)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Call(response.StatusCode, string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<JsonElement> HealthEntryAsync(HttpClient client, string name)
    {
        // A refused rail must not hide behind another check's 503, so read the body whatever the status.
        using var response = await client.GetAsync("/health");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return body.GetProperty("checks").EnumerateArray().Single(entry => entry.GetProperty("name").GetString() == name).Clone();
    }

    private static string Describe(Exception exception)
        => exception.InnerException is null ? exception.Message : exception.Message + " | " + Describe(exception.InnerException);
}

/// <summary>The shipped default (switch off) on the same Live, Platform-custody posture.</summary>
public sealed class SimulatedRailDisabledFlowTests(CustodyEnabledFactory factory)
    : CustodyFlowTestBase(factory), IClassFixture<CustodyEnabledFactory>
{
    [Fact]
    public async Task Switch_off_refuses_a_simulated_wallet_with_a_clear_code_and_still_mints_algorand()
    {
        var root = await RootLoginAsync();
        var holder = (await CreateActiveAdminAsync(root, root, "rail-off", NodeAdminPermissions.CustodyOperatorRoleId)).Token;

        var refused = await SendToAsync(HttpMethod.Post, Wallets, new { chain = "simulated", label = "zz-off" }, holder);
        refused.Status.Should().Be(HttpStatusCode.BadRequest, refused.Body.ToString());
        refused.Body.GetRawText().Should().Contain(AZOA.WebAPI.Providers.Blockchain.SimulatedRail.DisabledCode);
        (await SendToAsync(HttpMethod.Post, Wallets, new { chain = "algorand", label = "zz-on" }, holder))
            .Status.Should().Be(HttpStatusCode.Created);
        var providers = Factory.Services.GetRequiredService<IBlockchainProviderFactory>();
        providers.Invoking(factory => factory.GetProvider("Simulated", factory.DefaultNetwork))
            .Should().Throw<SimulatedRailUnavailableException>()
            .Which.Decision.RefusalCode.Should().Be(AZOA.WebAPI.Providers.Blockchain.SimulatedRail.DisabledCode);
    }
}
